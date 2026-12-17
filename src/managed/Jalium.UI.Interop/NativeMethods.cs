using System.Runtime.InteropServices;

namespace Jalium.UI.Interop;

/// <summary>
/// Rendering backend types.
/// </summary>
public enum RenderBackend
{
    Auto = 0,
    D3D12 = 1,
    Vulkan = 3,
    Metal = 5,
    Software = 7
}

/// <summary>
/// Rendering engine types. The engine determines how 2D vector graphics
/// are rasterized, orthogonal to the GPU backend (D3D12/Vulkan/Metal).
/// </summary>
public enum RenderingEngine
{
    /// <summary>Automatic: defaults to Impeller on all platforms.</summary>
    Auto = 0,
    /// <summary>Vello: GPU compute pipeline with prefix-sum tiling.</summary>
    Vello = 1,
    /// <summary>Impeller: tessellation-based pipeline (Flutter-derived).</summary>
    Impeller = 2
}

/// <summary>
/// Text metrics structure returned by native text measurement.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TextMetrics
{
    /// <summary>The width of the text layout area.</summary>
    public float Width;

    /// <summary>The height of the text layout area.</summary>
    public float Height;

    /// <summary>The natural line height (ascent + descent + lineGap).</summary>
    public float LineHeight;

    /// <summary>The baseline offset from the top.</summary>
    public float Baseline;

    /// <summary>The ascent of the font (above baseline).</summary>
    public float Ascent;

    /// <summary>The descent of the font (below baseline).</summary>
    public float Descent;

    /// <summary>The recommended line gap.</summary>
    public float LineGap;

    /// <summary>The number of lines in the layout.</summary>
    public uint LineCount;

    /// <summary>The width including trailing whitespace advances.</summary>
    public float WidthIncludingTrailingWhitespace;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeFontFaceMetrics
{
    internal uint StructSize;
    internal double SizeAdjust, Ascent, Descent, LineGap, VerticalAscent, VerticalDescent, VerticalLineGap;
    internal static NativeFontFaceMetrics From(Jalium.UI.Styling.CssFontFaceMetrics metrics) => new()
    {
        StructSize = 64, SizeAdjust = metrics.SizeAdjust, Ascent = metrics.Ascent, Descent = metrics.Descent,
        LineGap = metrics.LineGap, VerticalAscent = metrics.VerticalAscent, VerticalDescent = metrics.VerticalDescent, VerticalLineGap = metrics.VerticalLineGap,
    };
}

/// <summary>Font and single-glyph rulers in device-independent pixels.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FontUnitMetrics
{
    internal uint StructSize;
    public float XHeight;
    public float CapHeight;
    public float ZeroAdvance;
    public float IdeographicAdvance;
    public float Ascent;
    public float LineHeight;
    public uint Available;
    public float UnderlinePosition;
    public float UnderlineThickness;

    internal static FontUnitMetrics Fallback(double size, double ascent = double.NaN, double lineHeight = double.NaN) => new()
    {
        StructSize = 40, XHeight = (float)(size * .5), CapHeight = (float)(double.IsFinite(ascent) ? ascent : size),
        ZeroAdvance = (float)(size * .5), IdeographicAdvance = (float)size,
        Ascent = (float)(double.IsFinite(ascent) ? ascent : size), LineHeight = (float)(double.IsFinite(lineHeight) ? lineHeight : size * 1.2),
    };
}

/// <summary>Script-size percentages from a font's OpenType MATH table.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FontMathConstants
{
    internal uint StructSize;
    private uint _hasMathTable;
    public float ScriptPercentScaleDown;
    public float ScriptScriptPercentScaleDown;

    public readonly bool HasMathTable => _hasMathTable != 0;

    internal static FontMathConstants Fallback => new()
    {
        StructSize = 16,
        ScriptPercentScaleDown = .71f,
        ScriptScriptPercentScaleDown = .5041f,
    };
}

/// <summary>
/// Text hit-test result returned by native hit-testing APIs.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TextHitTestResult
{
    /// <summary>Character index at the hit point.</summary>
    public uint TextPosition;

    /// <summary>Non-zero if hit is on the trailing edge of the character.</summary>
    public int IsTrailingHit;

    /// <summary>Non-zero if the point is inside the text layout.</summary>
    public int IsInside;

    /// <summary>X position of the caret at this text position.</summary>
    public float CaretX;

    /// <summary>Y position of the caret.</summary>
    public float CaretY;

    /// <summary>Height of the caret.</summary>
    public float CaretHeight;
}

/// <summary>Bounds and UTF-16 offsets of the first visual fragment of a text range.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct TextRangeMetrics
{
    public uint TextPosition;
    public uint Length;
    public float X;
    public float Y;
    public float Width;
    public float Height;
}

/// <summary>
/// A shaped visual row with UTF-16 insertion offsets and glyph-edge affinities.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TextLineMetrics
{
    public uint TextPosition;
    public uint Length;
    public uint LeftCaretPosition;
    public uint RightCaretPosition;
    public int LeftBackwardAffinity;
    public int RightBackwardAffinity;
    public float X;
    public float Y;
    public float Width;
    public float Height;
}

/// <summary>Native method imports for the Jalium rendering engine.</summary>
internal static partial class NativeMethods
{
    private const string CoreLib = JaliumNativeLibraryNames.Core;
    private const string D3D12Lib = JaliumNativeLibraryNames.D3D12;
    private const string VulkanLib = JaliumNativeLibraryNames.Vulkan;
    private const string MetalLib = JaliumNativeLibraryNames.Metal;
    private const string SoftwareLib = JaliumNativeLibraryNames.Software;
    private const string PlatformLib = JaliumNativeLibraryNames.Platform;
    private const string TextLib = JaliumNativeLibraryNames.Text;

    [LibraryImport(TextLib, EntryPoint = "jalium_text_get_system_font_family_count")]
    internal static partial int TextGetSystemFontFamilyCount();

    [LibraryImport(TextLib, EntryPoint = "jalium_text_copy_system_font_family")]
    internal static unsafe partial int TextCopySystemFontFamily(
        int index,
        byte* buffer,
        int bufferSize);

    [LibraryImport(CoreLib, EntryPoint = "jalium_font_family_is_available", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int FontFamilyIsAvailable(string family);
    [LibraryImport(CoreLib, EntryPoint = "jalium_font_get_system_family_count")]
    internal static partial int FontGetSystemFamilyCount();
    [LibraryImport(CoreLib, EntryPoint = "jalium_font_copy_system_family")]
    internal static unsafe partial int FontCopySystemFamily(int index, byte* buffer, int capacity);

    // Per-backend "init attempted" flags. 0 = not yet, 1 = init() has been
    // invoked once (whether it succeeded or threw). Interlocked CAS so the
    // first-touch path through EnsureBackendInitialized is single-shot even
    // under racy access from background prewarm + UI thread.
    private static int s_d3d12InitTried;
    private static int s_vulkanInitTried;
    private static int s_metalInitTried;
    private static int s_softwareInitTried;

    /// <summary>
    /// Ensures the native init function for <paramref name="backend"/> has
    /// been invoked exactly once for the lifetime of the process. Calling this
    /// triggers LoadLibrary of the backend's native DLL via the first P/Invoke
    /// against it, which is what registers the backend's factory in the native
    /// registry. Repeated calls are a no-op. Safe to call from any thread.
    /// </summary>
    /// <remarks>
    /// <para>
    /// All backends — including <see cref="RenderBackend.Software"/> — are
    /// strictly lazy: their native DLLs are not brought into the process until
    /// the first call to <see cref="EnsureBackendInitialized"/> for that
    /// specific backend, which happens inside <see cref="RenderContext"/>'s
    /// constructor and inside <see cref="IsBackendAvailable"/>. This means a
    /// host that only ever uses the platform-default GPU backend (e.g. D3D12
    /// on Windows) never pays the LoadLibrary cost — or first-chance
    /// <see cref="DllNotFoundException"/> — for jalium.native.software, even
    /// though the C# type system would otherwise force its <c>SoftwareInit</c>
    /// P/Invoke to bind eagerly via a static constructor.
    /// </para>
    /// <para>
    /// <see cref="RenderBackend.Auto"/> is a request marker, not a concrete
    /// backend, and is intentionally a no-op here. Callers that need to
    /// materialize the platform default for an Auto request should resolve it
    /// through <see cref="RenderBackendSelector"/> first.
    /// </para>
    /// </remarks>
    internal static void EnsureBackendInitialized(RenderBackend backend)
    {
        switch (backend)
        {
            case RenderBackend.D3D12:
                if (Interlocked.CompareExchange(ref s_d3d12InitTried, 1, 0) == 0)
                {
                    TryInitializeBackend(D3D12Init);
                }
                break;
            case RenderBackend.Vulkan:
                if (Interlocked.CompareExchange(ref s_vulkanInitTried, 1, 0) == 0)
                {
                    TryInitializeBackend(VulkanInit);
                }
                break;
            case RenderBackend.Metal:
                if (Interlocked.CompareExchange(ref s_metalInitTried, 1, 0) == 0)
                {
                    TryInitializeBackend(MetalInit);
                }
                break;
            case RenderBackend.Software:
                if (Interlocked.CompareExchange(ref s_softwareInitTried, 1, 0) == 0)
                {
                    TryInitializeBackend(SoftwareInit);
                }
                break;
            case RenderBackend.Auto:
            default:
                // Auto is a request marker, not a concrete backend.
                break;
        }
    }

    [LibraryImport(D3D12Lib, EntryPoint = "jalium_d3d12_init")]
    private static partial void D3D12Init();

    [LibraryImport(VulkanLib, EntryPoint = "jalium_vulkan_init")]
    private static partial void VulkanInit();

    [LibraryImport(VulkanLib, EntryPoint = "jalium_vulkan_set_android_surface")]
    internal static unsafe partial int VulkanSetAndroidSurface(
        nint target, NativeSurfaceDescriptor* surface, int width, int height);

    [LibraryImport(MetalLib, EntryPoint = "jalium_metal_init")]
    private static partial void MetalInit();

    [LibraryImport(SoftwareLib, EntryPoint = "jalium_software_init")]
    private static partial void SoftwareInit();

    private static void TryInitializeBackend(Action init)
    {
        try
        {
            init();
        }
        catch (Exception ex) when (
            ex is DllNotFoundException or
            EntryPointNotFoundException or
            BadImageFormatException or
            TypeLoadException or
            MarshalDirectiveException or
            InvalidOperationException)
        {
            // Backend library not available on this platform — safe to ignore.
        }
        catch (Exception)
        {
            // Any other load failure is also non-fatal; the backend simply won't register.
        }
    }

    #region Context Management

    /// <summary>
    /// Creates a new Jalium rendering context.
    /// </summary>
    [DllImport(CoreLib, EntryPoint = "jalium_context_create", ExactSpelling = true)]
    internal static extern nint ContextCreate(RenderBackend backend);

    [LibraryImport(CoreLib, EntryPoint = "jalium_context_create_rasterizer")]
    internal static partial nint ContextCreateRasterizer();

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_create_offscreen")]
    internal static partial nint RenderTargetCreateOffscreen(nint context, int width, int height);

    /// <summary>
    /// Destroys a Jalium rendering context.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_context_destroy")]
    internal static partial void ContextDestroy(nint context);

    /// <summary>
    /// Gets the backend type of a context.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_context_get_backend")]
    internal static partial RenderBackend ContextGetBackend(nint context);

    /// <summary>
    /// Gets the last error code.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_context_get_last_error")]
    internal static partial int ContextGetLastError(nint context);

    /// <summary>
    /// Checks if the GPU device is still operational.
    /// Returns 0 if OK, non-zero if device lost.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_context_check_device_status")]
    internal static partial int ContextCheckDeviceStatus(nint context);

    /// <summary>
    /// Prepares the device and command queue without creating a window surface.
    /// Returns 0 on success; unsupported or failed preparation remains retryable.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_context_prewarm_device")]
    internal static partial int ContextPrewarmDevice(nint context);

    /// <summary>
    /// Sets the default rendering engine for new render targets on this context.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_context_set_default_engine")]
    internal static partial int ContextSetDefaultEngine(nint context, RenderingEngine engine);

    /// <summary>
    /// Gets the default rendering engine for a context.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_context_get_default_engine")]
    internal static partial RenderingEngine ContextGetDefaultEngine(nint context);

    #endregion

    #region Rendering Engine (Hot-Switch)

    /// <summary>
    /// Gets the active rendering engine for a render target.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_get_engine")]
    internal static partial RenderingEngine RenderTargetGetEngine(nint renderTarget);

    /// <summary>
    /// Sets the rendering engine for a render target (hot-switch).
    /// Takes effect at the next BeginDraw().
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_set_engine")]
    internal static partial int RenderTargetSetEngine(nint renderTarget, RenderingEngine engine);

    /// <summary>
    /// Mirrors native <c>JaliumGpuStats</c> — sequential layout matches the C struct.
    /// Used by the DevTools Perf tab to surface GPU resource usage.
    ///
    /// Frame-pacing fields (FrameGpuWaitNs / SwapBufferCount / LastFrameGpuWorkNs)
    /// are zero for backends that have not implemented the measurement yet;
    /// DevTools renders "—" for those cells.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct GpuStatsNative
    {
        public int GlyphSlotsUsed;
        public int GlyphSlotsTotal;
        public long GlyphBytes;
        public int PathEntries;
        public long PathBytes;
        public int TextureCount;
        public long TextureBytes;
        public long FrameGpuWaitNs;
        public int SwapBufferCount;
        public int Reserved0; // D3D12 Vello dispatch count; historical ABI slot.
        public long LastFramePresentToReadyNs;
        public long FrameWaitableWaitNs;
        public long PresentBlockNs;
        public long SoftwareRasterNs;
        public long SoftwarePixelsVisited;
        public long SoftwarePixelsBlended;
        public long SoftwareAaSamples;
        public long SoftwareClipRejectedPixels;
        public long SoftwareParallelNs;
        public long SoftwareCacheBytes;
        public long SoftwareEffectCacheHits;
        public long SoftwareEffectCacheMisses;
        public int SoftwareWorkerCount;
        public int SoftwareWorkerUtilizationPermille;
        public int SoftwareEffectCacheEntries;
        public int SoftwareGradientCacheEntries;
    }

    /// <summary>
    /// Snapshots GPU resource usage for a render target. Returns JALIUM_OK (0) on
    /// success, JALIUM_ERROR_NOT_SUPPORTED (3) if the backend hasn't implemented
    /// the query.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_query_gpu_stats")]
    internal static partial int RenderTargetQueryGpuStats(nint renderTarget, out GpuStatsNative stats);

    /// <summary>
    /// Mirrors native <c>JaliumGpuTimingStats</c> — per-category GPU work
    /// breakdown for the previously completed frame, sourced from hardware
    /// timestamp queries. Layout matches the C struct (Sequential, default pack).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct GpuTimingNative
    {
        public long TotalGpuNs;
        public long SdfRectNs;
        public long TextNs;
        public long BitmapNs;
        public long PathNs;
        public long BackdropNs;
        public long LiquidGlassNs;
        public long OtherNs;
        public int BatchCount;
        public int TimingValid;
    }

    /// <summary>
    /// Reads back hardware-timestamp GPU breakdown for the previous frame.
    /// Returns JALIUM_OK (0) on success (TimingValid may still be 0 if no
    /// frame has been decoded yet); JALIUM_ERROR_NOT_SUPPORTED (3) if the
    /// backend has no timestamp-query implementation at all.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_query_gpu_timing")]
    internal static partial int RenderTargetQueryGpuTiming(nint renderTarget, out GpuTimingNative timing);

    /// <summary>
    /// Returns the OS HANDLE (cast to nint) the render target uses as its
    /// frame-latency waitable, or 0 if the backend has none.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_get_frame_latency_waitable")]
    internal static partial nint RenderTargetGetFrameLatencyWaitable(nint renderTarget);

    /// <summary>
    /// Predicts whether jalium_render_target_resize to this size preserves the
    /// swap chain's pending presents (their retire signals keep pairing with
    /// what is queued). 1 = pending presents survive the resize;
    /// 0 = the resize rebuilds/discards pending presents (or the backend
    /// cannot answer — callers must treat 0 as invalidating).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_resize_preserves_pending_presents")]
    internal static partial int RenderTargetResizePreservesPendingPresents(
        nint renderTarget,
        int width,
        int height);

    /// <summary>
    /// Asks the backend to drop any reusable GPU / CPU caches it has accumulated
    /// (path tessellation results, rasterized text bitmaps, glyph atlas pages,
    /// gradient stops, etc). Invoked by the managed-side idle reclaimer once the
    /// app has been quiet long enough that holding the caches is no longer worth
    /// the memory; backends rebuild on demand on the next frame that needs them.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_reclaim_idle_resources")]
    internal static partial int RenderTargetReclaimIdleResources(nint renderTarget);

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_compact_idle_framebuffer_storage")]
    internal static partial int RenderTargetCompactIdleFramebufferStorage(nint renderTarget);

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_query_main_framebuffer_owned_bytes")]
    internal static partial int RenderTargetQueryMainFramebufferOwnedBytes(
        nint renderTarget,
        out ulong ownedBytes);

    /// <summary>
    /// Arms a one-shot back-buffer readback: the render target's NEXT EndDraw
    /// copies the finished back buffer to a CPU-readable staging resource right
    /// before Present. Returns JALIUM_OK (0) when latched;
    /// JALIUM_ERROR_NOT_SUPPORTED (3) on backends without a readback
    /// implementation (parity harness reports those as SKIP).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_request_readback")]
    internal static partial int RenderTargetRequestReadback(nint renderTarget);

    /// <summary>
    /// Fetches the pixels captured by the EndDraw that consumed the last
    /// RenderTargetRequestReadback. Blocks on the frame's fence, then writes
    /// tightly-packed BGRA8 rows (byte order B,G,R,A; raw backbuffer bytes —
    /// no un-premultiply) into <paramref name="buffer"/>, one row per
    /// <paramref name="bufferStride"/> bytes, top-down. MUST be called after
    /// the capturing EndDraw returned — never between BeginDraw and EndDraw.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_fetch_readback")]
    internal static unsafe partial int RenderTargetFetchReadback(
        nint renderTarget, byte* buffer, uint bufferStride, out int width, out int height);

    #endregion

    #region Render Target Management

    /// <summary>
    /// Creates a render target for a window handle.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_create_for_hwnd")]
    internal static partial nint RenderTargetCreateForHwnd(nint context, nint hwnd, int width, int height);

    /// <summary>
    /// Creates a render target with composition swap chain for per-pixel alpha transparency.
    /// Uses CreateSwapChainForComposition + DirectComposition.
    /// The window must have WS_EX_NOREDIRECTIONBITMAP extended style.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_create_for_composition")]
    internal static partial nint RenderTargetCreateForComposition(nint context, nint hwnd, int width, int height);

    /// <summary>
    /// Creates a render target from a platform-neutral surface descriptor.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_create_for_surface")]
    internal static partial nint RenderTargetCreateForSurface(nint context, in NativeSurfaceDescriptor surface, int width, int height);

    /// <summary>
    /// Creates a composition-capable render target from a platform-neutral surface descriptor.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_create_for_composition_surface")]
    internal static partial nint RenderTargetCreateForCompositionSurface(nint context, in NativeSurfaceDescriptor surface, int width, int height);

    /// <summary>
    /// Destroys a render target.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_destroy")]
    internal static partial void RenderTargetDestroy(nint renderTarget);

    /// <summary>
    /// Resizes a render target.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_resize")]
    internal static partial int RenderTargetResize(nint renderTarget, int width, int height);

    /// <summary>
    /// Begins a drawing session.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_begin_draw")]
    internal static partial int RenderTargetBeginDraw(nint renderTarget);

    /// <summary>
    /// Ends a drawing session.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_end_draw")]
    internal static partial int RenderTargetEndDraw(nint renderTarget);

    /// <summary>
    /// Clears the render target.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_clear")]
    internal static partial void RenderTargetClear(nint renderTarget, float r, float g, float b, float a);

    /// <summary>
    /// Sets whether VSync is enabled.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_set_vsync")]
    internal static partial void RenderTargetSetVSync(nint renderTarget, int enabled);

    /// <summary>
    /// Hands present pacing to the managed scheduler: BeginDraw stops waiting
    /// on the swap-chain frame-latency waitable (the caller consumes it via a
    /// thread-pool wait callback) and Present uses sync interval 0 so it never
    /// blocks on the compositor. No-op on backends without a waitable.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_set_external_present_pacing")]
    internal static partial void RenderTargetSetExternalPresentPacing(nint renderTarget, int enabled);

    /// <summary>
    /// Sets the path stencil-then-cover MSAA sample count (1/2/4/8). Applied at
    /// the next frame boundary; backends without an MSAA path renderer ignore it.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_set_path_msaa")]
    internal static partial void RenderTargetSetPathMsaa(nint renderTarget, uint sampleCount);

    /// <summary>
    /// Sets the DPI for the render target so D2D maps DIP coordinates to physical pixels.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_set_dpi")]
    internal static partial void RenderTargetSetDpi(nint renderTarget, float dpiX, float dpiY);

    /// <summary>
    /// Adds a dirty rectangle for partial rendering optimization.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_add_dirty_rect")]
    internal static partial void RenderTargetAddDirtyRect(nint renderTarget, float x, float y, float width, float height);

    /// <summary>
    /// Marks the entire render target as needing full redraw.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_set_full_invalidation")]
    internal static partial void RenderTargetSetFullInvalidation(nint renderTarget);

    // ── Retained GPU layers (damage-driven composited-animation fast path) ──
    // Realize a content-clean subtree into a persistent offscreen texture once,
    // then composite it as a transformed/opacity quad each frame. Returns 0 /
    // null when the backend lacks offscreen-RT capture so callers fall back.

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_supports_retained_layers")]
    internal static partial int RenderTargetSupportsRetainedLayers(nint renderTarget);

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_realize_layer_begin")]
    internal static partial nint RenderTargetRealizeLayerBegin(
        nint renderTarget, nint existingLayer, float x, float y, float w, float h);

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_realize_layer_end")]
    internal static partial void RenderTargetRealizeLayerEnd(nint renderTarget, nint layer);

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_composite_layer")]
    internal static partial void RenderTargetCompositeLayer(
        nint renderTarget, nint layer, float x, float y, float w, float h, float opacity);

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_destroy_retained_layer")]
    internal static partial void RenderTargetDestroyRetainedLayer(nint renderTarget, nint layer);

    /// <summary>
    /// Returns whether the render target supports partial redraw + dirty-rect presentation.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_supports_partial_presentation")]
    internal static partial int RenderTargetSupportsPartialPresentation(nint renderTarget);

    /// <summary>
    /// Creates a composition visual node for hosting external content (e.g. WebView).
    /// Returns a backend-specific COM pointer (IUnknown* on Windows).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_create_webview_visual")]
    internal static partial int RenderTargetCreateWebViewVisual(nint renderTarget, out nint visualTarget);

    /// <summary>
    /// Destroys a composition visual previously created by RenderTargetCreateWebViewVisual.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_destroy_webview_visual")]
    internal static partial int RenderTargetDestroyWebViewVisual(nint renderTarget, nint visualTarget);

    /// <summary>
    /// Updates the placement and clip rectangle of a composition visual created for WebView hosting.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_set_webview_visual_placement")]
    internal static partial int RenderTargetSetWebViewVisualPlacement(
        nint renderTarget,
        nint visualTarget,
        int x,
        int y,
        int width,
        int height,
        int contentOffsetX,
        int contentOffsetY);

    /// <summary>
    /// Off-thread animation probe (Increment 1 hard gate): creates a self-driving
    /// DComp child visual (solid-color content + autonomous offset animation).
    /// Returns the native visual pointer; non-zero result code means unsupported.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_create_anim_probe")]
    internal static partial int RenderTargetCreateAnimProbe(
        nint renderTarget,
        int x,
        int y,
        int width,
        int height,
        float travelPx,
        float periodSec,
        uint colorArgb,
        int vertical,
        out nint visualTarget);

    /// <summary>
    /// Destroys a probe visual previously created by RenderTargetCreateAnimProbe.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_destroy_anim_probe")]
    internal static partial int RenderTargetDestroyAnimProbe(nint renderTarget, nint visualTarget);

    #endregion

    #region Drawing Commands

    /// <summary>
    /// Draws a filled rectangle.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_fill_rectangle")]
    internal static partial void DrawFillRectangle(nint renderTarget, float x, float y, float width, float height, nint brush);

    /// <summary>
    /// Draws a rectangle outline.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_rectangle")]
    internal static partial void DrawRectangle(nint renderTarget, float x, float y, float width, float height, nint brush, float strokeWidth);

    /// <summary>
    /// Draws a filled rounded rectangle.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_fill_rounded_rectangle")]
    internal static partial void DrawFillRoundedRectangle(nint renderTarget, float x, float y, float width, float height, float radiusX, float radiusY, nint brush);

    /// <summary>
    /// Draws a rounded rectangle outline.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_rounded_rectangle")]
    internal static partial void DrawRoundedRectangle(nint renderTarget, float x, float y, float width, float height, float radiusX, float radiusY, nint brush, float strokeWidth);

    /// <summary>
    /// Draws a filled rounded rectangle with per-corner radii.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_fill_per_corner_rounded_rectangle")]
    internal static partial void FillPerCornerRoundedRectangle(nint renderTarget, float x, float y, float width, float height, float tl, float tr, float br, float bl, nint brush);

    /// <summary>
    /// Draws a rounded rectangle outline with per-corner radii.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_per_corner_rounded_rectangle")]
    internal static partial void DrawPerCornerRoundedRectangle(nint renderTarget, float x, float y, float width, float height, float tl, float tr, float br, float bl, nint brush, float strokeWidth);

    /// <summary>
    /// Draws a filled ellipse.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_fill_ellipse")]
    internal static partial void DrawFillEllipse(nint renderTarget, float centerX, float centerY, float radiusX, float radiusY, nint brush);

    /// <summary>
    /// Draws a batch of filled ellipses with per-ellipse color (5 floats each: cx, cy, rx, ry, packedRGBA).
    /// Single P/Invoke call for thousands of ellipses.
    /// </summary>
    /// <remarks>
    /// 用 <c>float*</c> 而非 <c>float[]</c>:LibraryImport 对 <c>float[]</c> 的默认
    /// <c>ArrayMarshaller</c> 即使是 blittable 也会 NativeMemory.Alloc + memcpy 一份新缓冲(每帧每次调用都做),
    /// 让 IL_STUB_PInvoke 成为 50% 级别的 CPU 热点。改成裸指针后调用方用 <c>fixed</c> pin 数组,零拷贝零分配。
    /// </remarks>
    [LibraryImport(CoreLib, EntryPoint = "jalium_fill_ellipse_batch")]
    internal static unsafe partial void FillEllipseBatch(nint renderTarget, float* data, uint count);

    /// <summary>
    /// Draws an ellipse outline.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_ellipse")]
    internal static partial void DrawEllipse(nint renderTarget, float centerX, float centerY, float radiusX, float radiusY, nint brush, float strokeWidth);

    /// <summary>
    /// Draws a line.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_line")]
    internal static partial void DrawLine(nint renderTarget, float x1, float y1, float x2, float y2, nint brush, float strokeWidth);

    /// <summary>
    /// Fills a polygon defined by an array of points.
    /// </summary>
    /// <param name="renderTarget">The render target.</param>
    /// <param name="points">Array of point coordinates (x0, y0, x1, y1, ...).</param>
    /// <param name="pointCount">Number of points.</param>
    /// <param name="brush">Brush to fill with.</param>
    /// <param name="fillRule">0 = EvenOdd, 1 = NonZero.</param>
    [LibraryImport(CoreLib, EntryPoint = "jalium_fill_polygon")]
    internal static unsafe partial void FillPolygon(nint renderTarget, float* points, int pointCount, nint brush, int fillRule);

    /// <summary>
    /// Draws a polygon outline.
    /// </summary>
    /// <param name="renderTarget">The render target.</param>
    /// <param name="points">Array of point coordinates (x0, y0, x1, y1, ...).</param>
    /// <param name="pointCount">Number of points.</param>
    /// <param name="brush">Brush for stroke.</param>
    /// <param name="strokeWidth">Width of stroke.</param>
    /// <param name="closed">Whether to close the polygon (1 = closed, 0 = open).</param>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_polygon")]
    internal static unsafe partial void DrawPolygon(nint renderTarget, float* points, int pointCount, nint brush, float strokeWidth, int closed, int lineJoin, float miterLimit);

    /// <summary>
    /// Fills a path with lines and bezier curves.
    /// Commands: tag 0 = LineTo [0,x,y], tag 1 = CubicBezierTo [1,cp1x,cp1y,cp2x,cp2y,ex,ey],
    ///           tag 2 = MoveTo [2,x,y], tag 3 = QuadBezierTo [3,cpx,cpy,ex,ey],
    ///           tag 4 = ArcTo [4,ex,ey,rx,ry,xRotDeg,largeArc,sweep], tag 5 = ClosePath [5].
    /// edgeMode: -1 = inherit / backend default, 1 = Aliased, 2 = Antialiased.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_fill_path")]
    internal static unsafe partial void FillPath(nint renderTarget, float startX, float startY, float* commands, int commandLength, nint brush, int fillRule, int edgeMode);

    /// <summary>
    /// Strokes a path with lines and bezier curves.
    /// lineCap: 0 = Butt, 1 = Square, 2 = Round.
    /// edgeMode: -1 = inherit / backend default, 1 = Aliased, 2 = Antialiased.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_stroke_path")]
    internal static unsafe partial void StrokePath(nint renderTarget, float startX, float startY, float* commands, int commandLength, nint brush, float strokeWidth, int closed, int lineJoin, float miterLimit, int lineCap,
        float* dashPattern, int dashCount, float dashOffset, int edgeMode);

    /// <summary>
    /// Fills a path with an additional integer-pixel translation (offsetX, offsetY)
    /// applied on top of the current transform stack for this single call. Equivalent
    /// to push_transform([1,0,0,1,ox,oy]) + fill_path + pop_transform but in 1 P/Invoke
    /// instead of 3 — saves two GC frame transitions per path draw.
    /// edgeMode: -1 = inherit / backend default, 1 = Aliased, 2 = Antialiased.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_fill_path_at")]
    internal static unsafe partial void FillPathAt(nint renderTarget, float offsetX, float offsetY, float startX, float startY, float* commands, int commandLength, nint brush, int fillRule, int edgeMode);

    /// <summary>
    /// Strokes a path with an additional integer-pixel translation applied on top of
    /// the current transform stack. Single-P/Invoke counterpart to
    /// push_transform + stroke_path + pop_transform.
    /// edgeMode: -1 = inherit / backend default, 1 = Aliased, 2 = Antialiased.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_stroke_path_at")]
    internal static unsafe partial void StrokePathAt(nint renderTarget, float offsetX, float offsetY, float startX, float startY, float* commands, int commandLength, nint brush, float strokeWidth, int closed, int lineJoin, float miterLimit, int lineCap,
        float* dashPattern, int dashCount, float dashOffset, int edgeMode);

    /// <summary>
    /// Unified path telemetry from jalium.native.core. Single source of truth
    /// for stroke/fill rect-cache hit/miss, source-space geometry cache (used
    /// by Vulkan's PathGeometryCache and D3D12's geometry layer), and
    /// CPU flatten / triangulate timing. Cumulative atomics since process
    /// start — DevTools subtracts last-frame snapshot to get per-frame
    /// deltas.
    /// Layout MUST stay in sync with JaliumPathStats in
    /// jalium_path_stats.h. Bumping the version field on the C side is the
    /// only way to detect mismatches at runtime.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct JaliumPathStats
    {
        public ulong Version;
        public ulong StrokeHits;
        public ulong StrokeMisses;
        public ulong StrokeRects;
        public ulong FillHits;
        public ulong FillMisses;
        public ulong FillRects;
        public ulong GeometryHits;
        public ulong GeometryMisses;
        public ulong FlattenNs;
        public ulong FlattenInputSegments;
        public ulong FlattenOutputVerts;
        public ulong TriangulateNs;
        public ulong TriangulateOk;
        public ulong TriangulateFail;
        public ulong CacheEvictions;
        // Reserve 16 ulong slots to match the C side's ABI cushion. The
        // backing array is fixed-size so the struct lays out byte-identical.
        private ulong _r0, _r1, _r2, _r3, _r4, _r5, _r6, _r7;
        private ulong _r8, _r9, _r10, _r11, _r12, _r13, _r14, _r15;
    }

    [LibraryImport(CoreLib, EntryPoint = "jalium_query_path_stats")]
    internal static unsafe partial void QueryPathStats(JaliumPathStats* outStats);

    [LibraryImport(CoreLib, EntryPoint = "jalium_reset_path_stats")]
    internal static partial void ResetPathStats();

    // Global text antialias mode. Mirrors managed Jalium.UI.Media.TextRenderingMode
    // (0=Auto, 1=Aliased, 2=Grayscale, 3=ClearType). Setting the value bumps an
    // internal generation token; backend glyph atlases compare against their
    // cached gen on the next frame and reset their CPU/GPU bitmaps to match.
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_set_global_antialias_mode")]
    internal static partial void SetGlobalTextAntialiasMode(int mode);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_get_global_antialias_mode")]
    internal static partial int GetGlobalTextAntialiasMode();

    /// <summary>
    /// Unified bitmap telemetry from jalium.native.core. Cross-backend
    /// (D3D12 + Vulkan + software all write into the same atomic state in
    /// core.dll), cumulative since process start. DevTools subtracts the
    /// last-frame snapshot to get per-frame deltas.
    ///
    /// Layout MUST stay in sync with JaliumBitmapStats in jalium_bitmap_stats.h.
    /// The version field on the C side detects ABI mismatch.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct JaliumBitmapStats
    {
        public ulong Version;
        public ulong UploadCount;
        public ulong UploadBytes;
        public ulong FastPathHits;
        public ulong DynamicReuses;
        public ulong MemcmpShortCircuits;
        public long  GpuResidentBytes;  // signed: producers Add(±bytes); net = live pinned bytes
        public ulong AtlasHits;
        public ulong CacheEvictions;
        // Reserved 16 ulong slots so the struct lays out byte-identical with
        // the C `reserved[16]` cushion.
        private ulong _r0, _r1, _r2, _r3, _r4, _r5, _r6, _r7;
        private ulong _r8, _r9, _r10, _r11, _r12, _r13, _r14, _r15;
    }

    [LibraryImport(CoreLib, EntryPoint = "jalium_query_bitmap_stats")]
    internal static unsafe partial void QueryBitmapStats(JaliumBitmapStats* outStats);

    [LibraryImport(CoreLib, EntryPoint = "jalium_reset_bitmap_stats")]
    internal static partial void ResetBitmapStats();

    /// <summary>
    /// Unified text-rendering telemetry from jalium.native.core. Cross-backend
    /// (D3D12 + Vulkan + software all feed the same atomics in core.dll).
    /// Covers the three caches on the DrawText hot path: shaped layout cache
    /// (D3D12TextFormat::CreateLayout), resolved-glyph instance cache
    /// (D3D12GlyphAtlas::GenerateGlyphs memo), and per-glyph rasterized atlas
    /// slot cache (D3D12GlyphAtlas::cache_). DevTools subtracts the
    /// last-frame snapshot to get per-frame deltas.
    ///
    /// Layout MUST stay in sync with JaliumTextStats in jalium_text_stats.h.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct JaliumTextStats
    {
        public ulong Version;
        public ulong LayoutHits;
        public ulong LayoutMisses;
        public ulong LayoutEvictions;
        public ulong InstanceHits;
        public ulong InstanceMisses;
        public ulong InstanceEvictions;
        public ulong GlyphRasterHits;
        public ulong GlyphRasterMisses;
        public ulong AtlasResets;
        public ulong DrawTextCalls;
        public ulong EmittedGlyphs;
        public ulong EmittedDecorations;
        // Reserved 16 ulong slots to match the C-side reserved[16] cushion.
        private ulong _r0, _r1, _r2, _r3, _r4, _r5, _r6, _r7;
        private ulong _r8, _r9, _r10, _r11, _r12, _r13, _r14, _r15;
    }

    [LibraryImport(CoreLib, EntryPoint = "jalium_query_text_stats")]
    internal static unsafe partial void QueryTextStats(JaliumTextStats* outStats);

    [LibraryImport(CoreLib, EntryPoint = "jalium_reset_text_stats")]
    internal static partial void ResetTextStats();


    // ═══════════════════════════════════════════════════════════════════════
    //  Ink layer bitmap + brush-shader pipeline
    // ═══════════════════════════════════════════════════════════════════════
    //
    //  The InkCanvas stores committed strokes in a persistent RGBA8 GPU
    //  bitmap. Brush shaders (user- or built-in-authored HLSL pixel
    //  shaders) run once per committed stroke and write pixels directly
    //  into that bitmap; per-frame cost collapses to a single blit into
    //  the main render target.
    //
    //  All five functions below are implemented with a full GPU brush-shader
    //  pipeline on D3D12, Vulkan and Metal. A zero/negative return
    //  only signals an exceptional failure — device lost, the runtime shader
    //  compiler (DXC) unavailable, or extreme out-of-memory — not a missing
    //  backend implementation.

    /// <summary>
    /// Allocates a persistent RGBA8 offscreen render target bitmap owned
    /// by <paramref name="contextHandle"/>. Returns 0 on failure.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_ink_layer_bitmap_create")]
    internal static partial nint InkLayerBitmapCreate(nint contextHandle, int width, int height);

    /// <summary>
    /// Releases the bitmap and its GPU texture.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_ink_layer_bitmap_destroy")]
    internal static partial void InkLayerBitmapDestroy(nint bitmap);

    /// <summary>
    /// Reallocates the backing texture. Contents reset to transparent.
    /// Returns 0 on success.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_ink_layer_bitmap_resize")]
    internal static partial int InkLayerBitmapResize(nint bitmap, int width, int height);

    /// <summary>
    /// Clears the bitmap to a premultiplied RGBA color.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_ink_layer_bitmap_clear")]
    internal static partial void InkLayerBitmapClear(nint bitmap, float r, float g, float b, float a);

    /// <summary>
    /// Compiles an HLSL pixel shader for the brush pipeline. The framework
    /// concatenates the shared preamble with <paramref name="brushMainHlsl"/>
    /// before compiling with the backend's HLSL compiler. <paramref name="blendMode"/> selects
    /// the PSO blend state (0=SourceOver, 1=Additive, 2=Erase).
    /// Returns 0 on failure (compilation error / out of memory).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_brush_shader_create", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint BrushShaderCreate(
        nint contextHandle,
        string shaderKey,
        string brushMainHlsl,
        int blendMode);

    /// <summary>
    /// Releases a brush shader and its cached PSO.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_brush_shader_destroy")]
    internal static partial void BrushShaderDestroy(nint shader);

    /// <summary>
    /// Runs <paramref name="shader"/> over the bbox region of
    /// <paramref name="bitmap"/>, reading stroke polyline points from
    /// <paramref name="strokePoints"/> (array of <see cref="BrushStrokePoint"/>,
    /// total byte length = <paramref name="pointCount"/> × 16). The
    /// <paramref name="constants"/> pointer must reference a filled
    /// <see cref="BrushConstantsNative"/> (80 bytes).
    /// <paramref name="extraParams"/> is an optional user-defined cbuffer
    /// (bound as <c>b1</c>) that custom brush shaders can read. Pass
    /// <c>null</c> / 0 when the shader uses only the standard b0 cbuffer.
    /// Returns a backend-agnostic <see cref="InkDispatchResult"/> code
    /// (native <c>JaliumInkDispatchResult</c>).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_ink_layer_bitmap_dispatch_brush")]
    internal static unsafe partial int InkLayerBitmapDispatchBrush(
        nint bitmap,
        nint shader,
        BrushStrokePoint* strokePoints,
        int pointCount,
        BrushConstantsNative* constants,
        void* extraParams,
        int extraParamsSize);

    /// <summary>
    /// Composites <paramref name="bitmap"/> onto the current render
    /// target at <paramref name="dstX"/>, <paramref name="dstY"/>. Uses
    /// premultiplied source-over. Must be called between
    /// BeginDraw/EndDraw on the destination render target.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_blit_ink_layer")]
    internal static partial void RenderTargetBlitInkLayer(
        nint renderTarget,
        nint bitmap,
        float dstX, float dstY,
        float opacity);

    /// <summary>
    /// Draws a content area border: fills with bottom-only rounded corners, strokes U-shape (no top).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_content_border")]
    internal static partial void DrawContentBorder(nint renderTarget, float x, float y, float width, float height,
        float blRadius, float brRadius, nint fillBrush, nint strokeBrush, float strokeWidth);

    /// <summary>
    /// Draws text.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_set_text_glyph_ranges")]
    internal static unsafe partial JaliumResult SetTextGlyphRanges(nint renderTarget, uint* pairs, uint count, int mode);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_text")]
    internal static unsafe partial void DrawTextRaw(nint renderTarget, char* text, int textLength, nint textFormat, float x, float y, float width, float height, nint brush);

    /// <summary>
    /// Bundles PushTransform(inverse) + DrawText + PopTransform into a
    /// single P/Invoke. Used by DrawText under a non-identity native
    /// matrix where the inverse is purely transient.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_text_with_inverse_transform")]
    internal static unsafe partial void DrawTextWithInverseRaw(
        nint renderTarget, char* text, int textLength, nint textFormat,
        float x, float y, float width, float height, nint brush,
        float* inverseMatrix);

    /// <summary>
    /// Draws a backdrop filter effect.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_backdrop_filter", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void DrawBackdropFilter(
        nint renderTarget,
        float x, float y, float width, float height,
        string backdropFilter,
        string material,
        string materialTint,
        float materialTintOpacity,
        float materialBlurRadius,
        float cornerRadiusTL,
        float cornerRadiusTR,
        float cornerRadiusBR,
        float cornerRadiusBL);

    /// <summary>
    /// Draws a backdrop filter effect with the extended material parameter set
    /// (adds noise intensity, saturation and luminosity for Acrylic/Mica).
    /// Backends without the extended path fall back to blur + tint only.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_backdrop_filter_ex", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void DrawBackdropFilterEx(
        nint renderTarget,
        float x, float y, float width, float height,
        string backdropFilter,
        string material,
        string materialTint,
        float materialTintOpacity,
        float materialBlurRadius,
        float noiseIntensity,
        float saturation,
        float luminosity,
        float cornerRadiusTL,
        float cornerRadiusTR,
        float cornerRadiusBR,
        float cornerRadiusBL);

    /// <summary>
    /// Draws an in-app backdrop material with the full parameter set
    /// (<see cref="BackdropMaterialDesc"/>: blur kernel + sigma, colour pipeline,
    /// tint with alpha, grain, opacity, per-corner rounding). Backends without
    /// the material path fall back to the blur/tint/noise/saturation/luminosity
    /// subset in native.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_backdrop_material")]
    internal static unsafe partial void DrawBackdropMaterial(nint renderTarget, BackdropMaterialDesc* desc);

    /// <summary>
    /// Draws a glowing border highlight effect for DevTools.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_glowing_border_highlight")]
    internal static partial void DrawGlowingBorderHighlight(
        nint renderTarget,
        float x, float y, float width, float height,
        float animationPhase,
        float glowColorR, float glowColorG, float glowColorB,
        float strokeWidth,
        float trailLength,
        float dimOpacity,
        float screenWidth, float screenHeight);

    /// <summary>
    /// Draws a glowing border transition effect between two elements.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_glowing_border_transition")]
    internal static partial void DrawGlowingBorderTransition(
        nint renderTarget,
        float fromX, float fromY, float fromWidth, float fromHeight,
        float toX, float toY, float toWidth, float toHeight,
        float headProgress, float tailProgress,
        float animationPhase,
        float glowColorR, float glowColorG, float glowColorB,
        float strokeWidth,
        float trailLength,
        float dimOpacity,
        float screenWidth, float screenHeight);

    /// <summary>
    /// Draws a ripple effect expanding from element border.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_ripple_effect")]
    internal static partial void DrawRippleEffect(
        nint renderTarget,
        float x, float y, float width, float height,
        float rippleProgress,
        float glowColorR, float glowColorG, float glowColorB,
        float strokeWidth,
        float dimOpacity,
        float screenWidth, float screenHeight);

    /// <summary>
    /// Begins capturing content into an offscreen bitmap for transition shader effects.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_transition_begin_capture")]
    internal static partial void TransitionBeginCapture(nint renderTarget, int slot,
        float x, float y, float w, float h);

    /// <summary>
    /// Ends capturing content for a transition slot and restores the main render target.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_transition_end_capture")]
    internal static partial void TransitionEndCapture(nint renderTarget, int slot);

    /// <summary>
    /// Draws the transition shader effect blending old and new content bitmaps.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_transition_shader")]
    internal static partial void DrawTransitionShader(nint renderTarget,
        float x, float y, float w, float h, float progress, int mode, float cornerRadius);

    /// <summary>
    /// Draws a previously captured transition bitmap to the current render target.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_captured_transition")]
    internal static partial void DrawCapturedTransition(nint renderTarget,
        int slot, float x, float y, float w, float h, float opacity);

    // ========================================================================
    // Element Effect Capture & Rendering
    // ========================================================================

    /// <summary>
    /// Begins capturing element content into an offscreen bitmap for effect processing.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_effect_begin_capture")]
    internal static partial void EffectBeginCapture(nint renderTarget,
        float x, float y, float w, float h);

    /// <summary>
    /// Ends capturing element content and restores the main render target.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_effect_end_capture")]
    internal static partial void EffectEndCapture(nint renderTarget);

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_supports_alpha_masks")]
    internal static partial int SupportsAlphaMasks(nint renderTarget);

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_supports_blend_modes")]
    internal static partial int SupportsBlendModes(nint renderTarget);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_blend_effect")]
    internal static partial JaliumResult DrawBlendEffect(nint renderTarget,
        uint mode, float x, float y, float w, float h);

    [LibraryImport(CoreLib, EntryPoint = "jalium_alpha_mask_begin_capture")]
    internal static partial JaliumResult BeginAlphaMaskCapture(nint renderTarget, float x, float y, float w, float h);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_alpha_mask_effect")]
    internal static partial JaliumResult DrawAlphaMaskEffect(nint renderTarget,
        ReadOnlySpan<byte> pixels, uint bytes, uint width, uint height, uint stride,
        float maskX, float maskY, float maskW, float maskH,
        float captureX, float captureY, float captureW, float captureH);

    /// <summary>
    /// Applies a Gaussian blur effect to the captured element content and draws it.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_blur_effect")]
    internal static partial void DrawBlurEffect(nint renderTarget,
        float x, float y, float w, float h, float radius,
        float uvOffsetX, float uvOffsetY);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_blur_effect_kernel")]
    internal static partial int DrawBlurEffectWithKernel(nint renderTarget,
        float x, float y, float w, float h, float radius, int kernelType,
        float uvOffsetX, float uvOffsetY);

    /// <summary>
    /// Applies a drop shadow effect to the captured element content and draws it.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_drop_shadow_effect")]
    internal static partial void DrawDropShadowEffect(nint renderTarget,
        float x, float y, float w, float h,
        float blurRadius, float offsetX, float offsetY,
        float r, float g, float b, float a,
        float uvOffsetX, float uvOffsetY,
        float cornerTL, float cornerTR, float cornerBR, float cornerBL);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_drop_shadow_effect_elliptical")]
    internal static partial JaliumResult DrawDropShadowEffectElliptical(nint renderTarget,
        float x, float y, float w, float h,
        float blurRadius, float offsetX, float offsetY,
        float r, float g, float b, float a,
        float uvOffsetX, float uvOffsetY,
        in NativeEllipticalClip contour);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_drop_shadow_effect_spread_elliptical")]
    internal static partial JaliumResult DrawDropShadowEffectSpreadElliptical(nint renderTarget,
        float x, float y, float w, float h,
        float blurRadius, float offsetX, float offsetY,
        float r, float g, float b, float a,
        float uvOffsetX, float uvOffsetY,
        in NativeEllipticalClip spreadContour);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_css_box_shadow_effect_elliptical")]
    internal static partial JaliumResult DrawCssBoxShadowEffectElliptical(nint renderTarget,
        float x, float y, float w, float h,
        float blurRadius, float offsetX, float offsetY,
        float r, float g, float b, float a,
        float uvOffsetX, float uvOffsetY,
        in NativeEllipticalClip originalContour,
        in NativeEllipticalClip spreadContour);

    [LibraryImport(CoreLib, EntryPoint = "jalium_paint_css_outer_shadow_layer_elliptical")]
    internal static partial JaliumResult PaintCssOuterShadowLayerElliptical(nint renderTarget,
        float x, float y, float w, float h,
        float blurRadius, float offsetX, float offsetY,
        float r, float g, float b, float a,
        in NativeEllipticalClip originalContour,
        in NativeEllipticalClip spreadContour);

    [LibraryImport(CoreLib, EntryPoint = "jalium_paint_css_inner_shadow_layer_elliptical")]
    internal static partial JaliumResult PaintCssInnerShadowLayerElliptical(nint renderTarget,
        float x, float y, float w, float h,
        float blurRadius, float offsetX, float offsetY, float spreadRadius,
        float r, float g, float b, float a,
        in NativeEllipticalClip contour);

    [LibraryImport(CoreLib, EntryPoint = "jalium_supports_css_shadow_layers")]
    internal static partial int SupportsCssShadowLayers(nint renderTarget);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_filter_drop_shadow_effect")]
    internal static partial JaliumResult DrawFilterDropShadowEffect(nint renderTarget,
        float x, float y, float w, float h,
        float captureX, float captureY, float captureW, float captureH,
        float blurRadius, float offsetX, float offsetY,
        float r, float g, float b, float a);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_css_text_shadows")]
    internal static partial JaliumResult DrawCssTextShadows(nint renderTarget,
        float x, float y, float w, float h,
        float captureX, float captureY, float captureW, float captureH,
        ReadOnlySpan<float> layers, uint layerCount);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_css_text_shadows_only")]
    internal static partial JaliumResult DrawCssTextShadowsOnly(nint renderTarget,
        float x, float y, float w, float h,
        float captureX, float captureY, float captureW, float captureH,
        ReadOnlySpan<float> layers, uint layerCount);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_outer_glow_effect")]
    internal static partial void DrawOuterGlowEffect(nint renderTarget,
        float x, float y, float w, float h,
        float glowSize, float r, float g, float b, float a, float intensity,
        float uvOffsetX, float uvOffsetY,
        float cornerTL, float cornerTR, float cornerBR, float cornerBL);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_inner_shadow_effect")]
    internal static partial void DrawInnerShadowEffect(nint renderTarget,
        float x, float y, float w, float h,
        float blurRadius, float offsetX, float offsetY,
        float r, float g, float b, float a,
        float uvOffsetX, float uvOffsetY,
        float cornerTL, float cornerTR, float cornerBR, float cornerBL);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_inner_shadow_effect_elliptical")]
    internal static partial JaliumResult DrawInnerShadowEffectElliptical(nint renderTarget,
        float x, float y, float w, float h,
        float blurRadius, float offsetX, float offsetY, float spreadRadius,
        float r, float g, float b, float a,
        float uvOffsetX, float uvOffsetY,
        in NativeEllipticalClip contour);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_inner_shadow_layer_elliptical")]
    internal static partial JaliumResult DrawInnerShadowLayerElliptical(nint renderTarget,
        float x, float y, float w, float h,
        float blurRadius, float offsetX, float offsetY, float spreadRadius,
        float r, float g, float b, float a,
        float uvOffsetX, float uvOffsetY,
        in NativeEllipticalClip contour);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_color_matrix_effect")]
    internal static partial void DrawColorMatrixEffect(nint renderTarget,
        float x, float y, float w, float h,
        ReadOnlySpan<float> matrix);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_color_matrix_chain_effect")]
    internal static partial JaliumResult DrawColorMatrixChainEffect(nint renderTarget,
        float x, float y, float w, float h,
        ReadOnlySpan<float> matrices, uint matrixCount);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_emboss_effect")]
    internal static partial void DrawEmbossEffect(nint renderTarget,
        float x, float y, float w, float h,
        float amount, float lightDirX, float lightDirY, float relief);

    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_shader_effect")]
    internal static partial void DrawShaderEffect(nint renderTarget,
        float x, float y, float w, float h,
        [In] byte[] shaderBytecode, uint shaderBytecodeSize,
        [In] float[] constants, uint constantFloatCount);

    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_get_last_shader_effect_result")]
    internal static partial JaliumResult GetLastShaderEffectResult(nint renderTarget);

    // HLSL-source custom shader effect — the cross-backend path. Both backends
    // compile the supplied SM6 HLSL at runtime (D3D12: D3DCompile, Vulkan:
    // DXC→SPIR-V), so an effect that carries HLSL source works on either backend
    // (the byte[] DXBC path above is D3D12-only — Vulkan can't consume it).
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_shader_effect_hlsl", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void DrawShaderEffectFromSource(nint renderTarget,
        float x, float y, float w, float h,
        string hlslSource,
        [In] float[] constants, uint constantFloatCount);

    /// <summary>
    /// Draws a liquid glass effect with SDF-based refraction, highlight, and inner shadow.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_liquid_glass")]
    internal static partial void DrawLiquidGlass(
        nint renderTarget,
        float x, float y, float width, float height,
        float cornerRadius,
        float blurRadius,
        float refractionAmount,
        float chromaticAberration,
        float tintR, float tintG, float tintB, float tintOpacity,
        float lightX, float lightY,
        float highlightBoost,
        int shapeType,
        float shapeExponent,
        int neighborCount,
        float fusionRadius,
        nint neighborData);

    #endregion

    #region Transform and Clip

    /// <summary>
    /// Pushes a transform matrix.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_push_transform")]
    internal static unsafe partial void PushTransform(nint renderTarget, float* matrix);

    /// <summary>
    /// Pops the current transform.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_pop_transform")]
    internal static partial void PopTransform(nint renderTarget);

    /// <summary>
    /// Pushes a clip rectangle.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_push_clip")]
    internal static partial void PushClip(nint renderTarget, float x, float y, float width, float height);

    /// <summary>
    /// Pushes a clip rectangle with ALIASED anti-aliasing (hard pixel boundary).
    /// Used for dirty region clips where semi-transparent edges cause artifacts.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_push_clip_aliased")]
    internal static partial void PushClipAliased(nint renderTarget, float x, float y, float width, float height);

    /// <summary>
    /// Pushes a rounded rectangle clip using a geometry mask layer.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_push_rounded_rect_clip")]
    internal static partial void PushRoundedRectClip(nint renderTarget, float x, float y, float width, float height, float rx, float ry);

    [LibraryImport(CoreLib, EntryPoint = "jalium_push_elliptical_rect_clip")]
    internal static partial JaliumResult PushEllipticalRectClip(nint renderTarget, in NativeEllipticalClip clip);

    [LibraryImport(CoreLib, EntryPoint = "jalium_push_path_clip")]
    internal static unsafe partial JaliumResult PushPathClip(nint renderTarget,
        float startX, float startY, float* commands, uint commandLength, int fillRule);

    [LibraryImport(CoreLib, EntryPoint = "jalium_push_stroke_path_clip")]
    internal static unsafe partial JaliumResult PushStrokePathClip(nint target,
        float startX, float startY, float* commands, uint length, float width,
        int closed, int join, float miter, int cap, float* dash, uint dashCount,
        float phase, int edgeMode);

    /// <summary>
    /// Pushes a per-corner rounded-rect clip with independent radii for each corner.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_push_per_corner_rounded_rect_clip")]
    internal static partial void PushPerCornerRoundedRectClip(nint renderTarget,
        float x, float y, float width, float height,
        float tl, float tr, float br, float bl);

    /// <summary>
    /// Pushes an INVERSE (exclude) rounded rectangle clip: subsequent drawing keeps
    /// only the area OUTSIDE the rounded rect (its interior is masked away). Used by
    /// glow/highlight overlays that hug an element's edge. Pop with PopClip. Backends
    /// without inverse-clip support push a balanced no-op clip and draw unmasked.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_push_rounded_rect_clip_exclude")]
    internal static partial void PushRoundedRectClipExclude(nint renderTarget, float x, float y, float width, float height, float rx, float ry);

    /// <summary>
    /// Pops the current clip.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_pop_clip")]
    internal static partial void PopClip(nint renderTarget);

    /// <summary>
    /// Punches a transparent rectangular hole in the current render target.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_punch_transparent_rect")]
    internal static partial void PunchTransparentRect(nint renderTarget, float x, float y, float width, float height);

    /// <summary>
    /// Pushes an opacity value.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_push_opacity")]
    internal static partial void PushOpacity(nint renderTarget, float opacity);

    /// <summary>
    /// Pops the current opacity.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_pop_opacity")]
    internal static partial void PopOpacity(nint renderTarget);

    /// <summary>
    /// Sets the current shape type for SDF rect rendering.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_set_shape_type")]
    internal static partial void SetShapeType(nint renderTarget, int type, float n);

    #endregion

    #region Brush Management

    /// <summary>
    /// Creates a solid color brush.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_brush_create_solid")]
    internal static partial nint BrushCreateSolid(nint context, float r, float g, float b, float a);

    /// <summary>
    /// Creates a linear gradient brush.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_brush_create_linear_gradient")]
    internal static partial nint BrushCreateLinearGradient(
        nint context,
        float startX, float startY, float endX, float endY,
        float[] stops, uint stopCount,
        uint extendMode);

    /// <summary>
    /// Creates a radial gradient brush.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_brush_create_radial_gradient")]
    internal static partial nint BrushCreateRadialGradient(
        nint context,
        float centerX, float centerY, float radiusX, float radiusY,
        float originX, float originY,
        float[] stops, uint stopCount,
        uint extendMode);

    [LibraryImport(CoreLib, EntryPoint = "jalium_brush_set_color_interpolation_mode")]
    internal static partial JaliumResult BrushSetColorInterpolationMode(nint brush, uint mode);

    [LibraryImport(CoreLib, EntryPoint = "jalium_brush_set_paint_transform")]
    internal static partial JaliumResult BrushSetPaintTransform(nint brush, float[] matrix);

    [LibraryImport(CoreLib, EntryPoint = "jalium_brush_set_radial_geometry")]
    internal static partial JaliumResult BrushSetRadialGeometry(nint brush, float focalRadius, uint flags);

    /// <summary>
    /// Destroys a brush.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_brush_destroy")]
    internal static partial void BrushDestroy(nint brush);

    #endregion

    #region Text Format Management

    /// <summary>
    /// Creates a text format.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_create", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint TextFormatCreate(nint context, string fontFamily, float fontSize, int fontWeight, int fontStyle);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_create_with_width", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint TextFormatCreateWithWidth(nint context, string fontFamily, float fontSize,
        int fontWeight, int fontStyle, float widthPercentage);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_fallbacks")]
    internal static unsafe partial int TextFormatSetFontFallbacks(nint format, nint* fallbacks, uint count);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_size_adjust")]
    internal static unsafe partial int TextFormatSetFontSizeAdjust(nint format, uint metric, double aspect, uint opticalMode, Styling.FontVariation* axes, uint count, out float usedSize);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_face_metrics")]
    internal static partial int TextFormatSetFontFaceMetrics(nint format, in NativeFontFaceMetrics metrics, out float usedSize);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_get_font_ink_bounds", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int TextFormatGetFontInkBounds(nint format, string text, uint length, out TextRangeMetrics bounds);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_get_font_aspect_metric")]
    internal static partial int TextFormatGetFontAspectMetric(nint format, uint metric, out double aspect);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_optical_variations")]
    internal static unsafe partial int TextFormatSetFontOpticalVariations(nint format, Styling.FontVariation* axes, uint count, uint mode);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_variations")]
    internal static unsafe partial int TextFormatSetFontVariations(nint format, Styling.FontVariation* axes, uint count);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_direction")]
    internal static partial int TextFormatSetDirection(nint format, int direction);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_features")]
    internal static unsafe partial int TextFormatSetFontFeatures(nint format, Media.FontFeature* features, uint count);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_get_font_feature_support")]
    internal static unsafe partial int TextFormatGetFontFeatureSupport(nint format, uint tables, uint* tags, uint count, byte* supported);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_caps")]
    internal static unsafe partial int TextFormatSetFontCaps(nint format, uint variant, int synthesize, byte* language, uint languageLength);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_caps_context")]
    internal static partial int TextFormatSetFontCapsContext(nint format, uint boundaries);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_caps_continuation")]
    internal static partial int TextFormatSetFontCapsContinuation(nint format, uint operation);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_orientation")]
    internal static partial int TextFormatSetOrientation(nint format, int orientation, int baseline);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_emoji")]
    internal static partial int TextFormatSetFontEmoji(nint format, uint variant, uint after);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_position")]
    internal static partial int TextFormatSetFontPosition(nint format, uint variant, uint flags, uint runMode);

    [StructLayout(LayoutKind.Sequential)]
    internal struct UnicodeRange { internal uint First, Last; }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct FontDisplayEntry
    {
        internal nint Format;
        internal UnicodeRange* Ranges;
        internal uint RangeCount, Flags;
    }

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_unicode_ranges")]
    internal static unsafe partial int TextFormatSetUnicodeRanges(nint format, UnicodeRange* ranges, uint count, int enabled);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_get_character_coverage")]
    internal static unsafe partial int TextFormatGetCharacterCoverage(nint format, uint* characters, uint count, byte* supported);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_font_display")]
    internal static unsafe partial int TextFormatSetFontDisplay(nint format, FontDisplayEntry* entries, uint count);

    /// <summary>
    /// Destroys a text format.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_destroy")]
    internal static partial void TextFormatDestroy(nint textFormat);

    /// <summary>
    /// Sets text alignment.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_alignment")]
    internal static partial void TextFormatSetAlignment(nint textFormat, int alignment);

    /// <summary>
    /// Sets paragraph alignment.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_paragraph_alignment")]
    internal static partial void TextFormatSetParagraphAlignment(nint textFormat, int alignment);

    /// <summary>
    /// Sets text trimming mode.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_trimming")]
    internal static partial void TextFormatSetTrimming(nint textFormat, int trimming);

    /// <summary>
    /// Sets word wrapping mode (0=wrap, 1=no_wrap, 2=character, 3=emergency_break).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_word_wrapping")]
    internal static partial void TextFormatSetWordWrapping(nint textFormat, int wrapping);

    /// <summary>
    /// Sets line spacing (method: 0=default, 1=uniform, 2=proportional).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_line_spacing")]
    internal static partial void TextFormatSetLineSpacing(nint textFormat, int method, float spacing, float baseline);

    /// <summary>
    /// Sets maximum number of lines (0 = unlimited).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_max_lines")]
    internal static partial void TextFormatSetMaxLines(nint textFormat, uint maxLines);

    /// <summary>
    /// Sets the per-format text rendering (anti-alias) mode mirroring
    /// <see cref="Jalium.UI.Media.TextRenderingMode"/>:
    /// 0=Auto, 1=Aliased, 2=Grayscale, 3=ClearType. Auto falls through to
    /// the process-wide <c>jalium_text_set_global_antialias_mode</c>.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_text_rendering_mode")]
    internal static partial void TextFormatSetTextRenderingMode(nint textFormat, int mode);

    /// <summary>
    /// Sets the per-format text formatting mode mirroring
    /// <see cref="Jalium.UI.Media.TextFormattingMode"/>:
    /// 0=Ideal (resolution-independent metrics), 1=Display (pixel-snapped).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_text_formatting_mode")]
    internal static partial void TextFormatSetTextFormattingMode(nint textFormat, int mode);

    /// <summary>
    /// Sets the per-format text hinting mode mirroring
    /// <see cref="Jalium.UI.Media.TextHintingMode"/>:
    /// 0=Auto, 1=Fixed, 2=Animated. Animated is the mode WPF storyboards
    /// switch to during sub-pixel slide / fade so the hinting doesn't pop
    /// a pixel mid-animation.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_text_hinting_mode")]
    internal static partial void TextFormatSetTextHintingMode(nint textFormat, int mode);

    /// <summary>
    /// Sets per-format sub-pixel glyph positioning. Off (default) snaps every
    /// glyph pen to a whole physical pixel; on keeps 1/8-pixel phases measured
    /// from the final screen position, so a run can slide or scale without
    /// each glyph stepping a whole pixel at its own instant. Managed DrawText
    /// enables it for text rendered under a live scale transform.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_set_subpixel_positioning")]
    internal static partial void TextFormatSetSubpixelPositioning(nint textFormat, int enabled);

    /// <summary>
    /// Hit-tests a point against a text layout.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_hit_test_point", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int TextFormatHitTestPoint(nint textFormat, string text, int textLength,
        float maxWidth, float maxHeight, float pointX, float pointY, out TextHitTestResult result);

    /// <summary>
    /// Gets caret position for a given text index.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_hit_test_text_position", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int TextFormatHitTestTextPosition(nint textFormat, string text, int textLength,
        float maxWidth, float maxHeight, uint textPosition, int isTrailingHit, out TextHitTestResult result);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_hit_test_text_range", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int TextFormatHitTestTextRange(nint textFormat, string text, int textLength,
        float maxWidth, float maxHeight, uint textPosition, uint length, out TextRangeMetrics result);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_get_line_metrics", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int TextFormatGetLineMetrics(nint textFormat, string text, int textLength,
        float maxWidth, float maxHeight, uint textPosition, int backwardAffinity, out TextLineMetrics result);

    /// <summary>
    /// Measures text and returns metrics.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ParagraphSpan
    {
        internal nint Format;
        internal uint TextPosition, Length;
        internal float R, G, B, A;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ParagraphSpacingUnit
    {
        internal uint TextPosition, Length;
        internal float Spacing;
        internal uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ParagraphAdvanceUnit
    {
        internal uint TextPosition, Length;
        internal float Spacing, Leading, Trailing;
        internal uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ParagraphCombineUnit
    {
        internal uint TextPosition, Length;
        internal float Em;
        internal int Direction;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ParagraphLineMetrics
    {
        internal TextLineMetrics Line;
        internal float Baseline;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ParagraphFragment
    {
        internal uint TextPosition, Length, SpanIndex;
        internal float X, Width;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ParagraphCaret
    {
        internal uint TextPosition;
        internal int BackwardAffinity;
        internal float X;
    }

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreate(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, float width, float minLineHeight, int alignment, int direction);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create_spaced", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreateSpaced(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, ParagraphSpacingUnit* units, uint unitCount,
        float width, float minLineHeight, int direction);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create_context_spaced", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreateContextSpaced(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, ParagraphSpacingUnit* units, uint unitCount,
        float width, float minLineHeight, int direction);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create_advanced", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreateAdvanced(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, ParagraphAdvanceUnit* units, uint unitCount,
        float width, float minLineHeight, int direction);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create_context_advanced", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreateContextAdvanced(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, ParagraphAdvanceUnit* units, uint unitCount,
        float width, float minLineHeight, int direction);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create_with_wrapping", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreateWithWrapping(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, float width, float minLineHeight, int alignment, int direction, int wrapping);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create_vertical", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreateVertical(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, float inlineSize, float minColumnWidth, int alignment, int direction, int wrapping);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create_vertical_advanced", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreateVerticalAdvanced(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, ParagraphAdvanceUnit* units, uint unitCount,
        float inlineSize, float minColumnWidth, int direction, int contextPaint);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create_upright", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreateUpright(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, float inlineSize, float minColumnWidth, int alignment, int direction, int wrapping);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create_upright_advanced", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreateUprightAdvanced(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, ParagraphAdvanceUnit* units, uint unitCount,
        float inlineSize, float minColumnWidth, int direction, int contextPaint);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_create_combined", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint TextParagraphCreateCombined(nint format, string text, uint length,
        ParagraphSpan* spans, uint spanCount, ParagraphCombineUnit* combined, uint combinedCount,
        ParagraphAdvanceUnit* advances, uint advanceCount, float inlineSize, float minColumnWidth,
        int alignment, int direction, int wrapping, int orientation, int contextPaint);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_destroy")]
    internal static partial void TextParagraphDestroy(nint paragraph);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_line_count")]
    internal static partial uint TextParagraphLineCount(nint paragraph);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_get_line")]
    internal static partial int TextParagraphGetLine(nint paragraph, uint line, out ParagraphLineMetrics result);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_get_fragments")]
    internal static unsafe partial int TextParagraphGetFragments(nint paragraph, uint line,
        ParagraphFragment* results, uint capacity, out uint count);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_get_caret")]
    internal static partial int TextParagraphGetCaret(nint paragraph, uint line, uint position,
        int backwardAffinity, out ParagraphCaret result);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_hit_test")]
    internal static partial int TextParagraphHitTest(nint paragraph, uint line, float x, out ParagraphCaret result);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_get_selection")]
    internal static unsafe partial int TextParagraphGetSelection(nint paragraph, uint line, uint start,
        uint length, TextRangeMetrics* results, uint capacity, out uint count);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_get_source_bounds")]
    internal static partial int TextParagraphGetSourceBounds(nint paragraph, uint line, uint start,
        uint length, out TextRangeMetrics result);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_get_caps_operations")]
    internal static unsafe partial int TextParagraphGetCapsOperations(nint paragraph, byte* operations, uint length);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_get_position_modes")]
    internal static unsafe partial int TextParagraphGetPositionModes(nint paragraph, byte* modes, uint length);
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_paragraph_navigate_word", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial int TextParagraphNavigateWord(nint* paragraphs, uint* offsets, uint count,
        string text, uint length, uint position, uint selectionStart, uint selectionLength,
        int direction, int backwardAffinity, out ParagraphCaret result);
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_draw_paragraph_line")]
    internal static partial int DrawParagraphLine(nint target, nint paragraph, uint line, float x, float y, float opacity);
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_draw_paragraph_slice")]
    internal static partial int DrawParagraphSlice(nint target, nint paragraph, uint line, float x, float y,
        uint start, uint length, float r, float g, float b, float a);
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_draw_paragraph_brush")]
    internal static partial int DrawParagraphBrush(nint target, nint paragraph, uint line, float x, float y,
        uint start, uint length, nint brush);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_measure_text", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int TextFormatMeasureText(nint textFormat, string text, int textLength, float maxWidth, float maxHeight, out TextMetrics metrics);

    /// <summary>
    /// Gets font metrics without measuring text.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_get_font_metrics")]
    internal static partial int TextFormatGetFontMetrics(nint textFormat, out TextMetrics metrics);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_get_font_unit_metrics")]
    internal static partial int TextFormatGetFontUnitMetrics(nint textFormat, ref FontUnitMetrics metrics);

    [LibraryImport(CoreLib, EntryPoint = "jalium_text_format_get_font_math_constants")]
    internal static partial int TextFormatGetFontMathConstants(nint textFormat, ref FontMathConstants constants);

    [LibraryImport(CoreLib, EntryPoint = "jalium_font_resource_register", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint FontResourceRegister(string family, nint data, uint size);

    [LibraryImport(CoreLib, EntryPoint = "jalium_font_resource_acquire", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint FontResourceAcquire(string family);

    [LibraryImport(CoreLib, EntryPoint = "jalium_font_resource_release")]
    internal static partial void FontResourceRelease(nint resource);

    #endregion

    #region Bitmap Management

    /// <summary>
    /// Creates a bitmap from encoded image data.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_bitmap_create_from_memory")]
    internal static partial nint BitmapCreateFromMemory(nint context, [In] byte[] data, uint dataSize);

    /// <summary>
    /// Creates a bitmap from raw BGRA8 pixel data. Pixels are STRAIGHT
    /// (non-premultiplied) alpha regardless of backend; the native backend
    /// premultiplies internally where its blend requires it (D3D12 on upload,
    /// Vulkan while packing replay staging, software blends straight). Callers
    /// must not premultiply and stay backend-agnostic.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_bitmap_create_from_pixels")]
    internal static partial nint BitmapCreateFromPixels(nint context, [In] byte[] pixels, uint width, uint height, uint stride);

    /// <summary>
    /// Gets the width of a bitmap.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_bitmap_get_width")]
    internal static partial uint BitmapGetWidth(nint bitmap);

    /// <summary>
    /// Gets the height of a bitmap.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_bitmap_get_height")]
    internal static partial uint BitmapGetHeight(nint bitmap);

    /// <summary>
    /// Updates an existing bitmap's pixels in place. Avoids the per-frame texture
    /// recreation that thrashes the swap chain when a video / WriteableBitmap streams
    /// frames at 30+fps. Pixels are STRAIGHT (non-premultiplied) alpha; the native
    /// backend premultiplies internally where its blend requires it. Returns 1 on
    /// success, 0 on failure (size mismatch / unsupported backend).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_bitmap_update_pixels")]
    internal static partial int BitmapUpdatePixels(nint bitmap, [In] byte[] pixels, uint width, uint height, uint stride);

    /// <summary>
    /// Destroys a bitmap.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_bitmap_destroy")]
    internal static partial void BitmapDestroy(nint bitmap);

    /// <summary>
    /// Draws a bitmap.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_bitmap")]
    internal static partial void DrawBitmap(nint renderTarget, nint bitmap, float x, float y, float width, float height, float opacity);

    /// <summary>
    /// Draws a bitmap with explicit scaling-mode selection.
    /// scalingMode values mirror <see cref="Jalium.UI.Media.BitmapScalingMode"/> integer ordinals
    /// (Unspecified=0, LowQuality=1, HighQuality=2, NearestNeighbor=3, Linear=4, Fant=5).
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_bitmap_ex")]
    internal static partial void DrawBitmapEx(nint renderTarget, nint bitmap, float x, float y, float width, float height, float opacity, int scalingMode);

    /// <summary>
    /// Draws a native video surface (BGRA8 staged on Unlock, or future
    /// platform-imported D3D11 / VkImage / AHardwareBuffer / IOSurface).
    /// Pairs with <c>jalium_video_surface_create</c> in jalium_video_surface.h.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_render_target_draw_video_surface")]
    internal static partial void DrawVideoSurface(nint renderTarget, nint videoSurface,
        float x, float y, float width, float height, float opacity, int scalingMode);

    /// <summary>
    /// Captures the desktop area at the specified screen coordinates.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_capture_desktop_area")]
    internal static partial void CaptureDesktopArea(nint renderTarget, int screenX, int screenY, int width, int height);

    /// <summary>
    /// Draws the cached desktop capture with blur and tint overlay.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_draw_desktop_backdrop")]
    internal static partial void DrawDesktopBackdrop(
        nint renderTarget,
        float x, float y, float w, float h,
        float blurRadius,
        float tintR, float tintG, float tintB, float tintOpacity,
        float noiseIntensity, float saturation);

    #endregion

    #region Backend Registration

    /// <summary>
    /// Checks if a backend is available.
    /// </summary>
    [LibraryImport(CoreLib, EntryPoint = "jalium_is_backend_available")]
    private static partial int IsBackendAvailableNative(RenderBackend backend);

    /// <summary>
    /// Public availability probe. Performs the lazy backend init for the
    /// requested backend before delegating to the native registry, so a
    /// caller asking "is Vulkan available?" initializes jalium.native.vulkan
    /// before its availability query resolves the Windows Vulkan runtime.
    /// This also keeps vulkan-1.dll lazy when the backend is statically linked by AOT.
    /// </summary>
    internal static int IsBackendAvailable(RenderBackend backend)
    {
        EnsureBackendInitialized(backend);
        return IsBackendAvailableNative(backend);
    }

    #endregion

    #region Platform Library (jalium.native.platform)

    // --- Platform Initialization ---

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_init")]
    internal static partial int PlatformInit();

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_shutdown")]
    internal static partial void PlatformShutdown();

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_get_current")]
    internal static partial int PlatformGetCurrent();

    // --- Window Management ---

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_create")]
    internal static partial nint WindowCreate(ref NativePlatformWindowParams windowParams);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_destroy")]
    internal static partial void WindowDestroy(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_show")]
    internal static partial void WindowShow(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_hide")]
    internal static partial void WindowHide(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_title", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial void WindowSetTitle(nint window, string title);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_resize")]
    internal static partial void WindowResize(nint window, int width, int height);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_move")]
    internal static partial void WindowMove(nint window, int x, int y);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_state")]
    internal static partial void WindowSetState(nint window, int state);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_get_state")]
    internal static partial int WindowGetState(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_get_native_handle")]
    internal static partial nint WindowGetNativeHandle(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_get_surface")]
    internal static partial NativeSurfaceDescriptor WindowGetSurface(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_get_portal_parent_handle")]
    internal static partial uint WindowGetPortalParentHandle(
        nint window, nint utf8Buffer, uint bufferSize);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_get_portal_parent_handle_for_native_handle")]
    internal static partial uint WindowGetPortalParentHandleForNativeHandle(
        nint nativeHandle, nint utf8Buffer, uint bufferSize);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_invalidate")]
    internal static partial void WindowInvalidate(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_cursor")]
    internal static partial void WindowSetCursor(nint window, int cursorShape);

    [LibraryImport(
        PlatformLib,
        EntryPoint = "jalium_window_update_ime_context",
        StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int WindowUpdateImeContext(
        nint window,
        int enabled,
        string? utf8Text,
        int cursorByteOffset,
        int anchorByteOffset,
        int x,
        int y,
        int width,
        int height);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_get_client_size")]
    internal static partial void WindowGetClientSize(nint window, out int width, out int height);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_get_position")]
    internal static partial void WindowGetPosition(nint window, out int x, out int y);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_get_dpi_scale")]
    internal static partial float WindowGetDpiScale(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_get_monitor_refresh_rate")]
    internal static partial int WindowGetMonitorRefreshRate(nint window);

    // --- Window management extensions ---

    /// <summary>Mirror of the native JaliumMonitorInfo struct (jalium_platform.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeMonitorInfo
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int WorkX;
        public int WorkY;
        public int WorkWidth;
        public int WorkHeight;
        public float Scale;
        public int RefreshRate;
        public int IsPrimary;
    }

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_get_monitor_count")]
    internal static partial int PlatformGetMonitorCount();

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_set_double_click_settings")]
    internal static partial int PlatformSetDoubleClickSettings(uint milliseconds, float distance);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_get_monitor_info")]
    internal static partial int PlatformGetMonitorInfo(int index, out NativeMonitorInfo info);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_min_max_size")]
    internal static partial int WindowSetMinMaxSize(
        nint window, int minWidth, int minHeight, int maxWidth, int maxHeight);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_begin_move_drag")]
    internal static partial int WindowBeginMoveDrag(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_begin_resize_drag")]
    internal static partial int WindowBeginResizeDrag(nint window, int edge);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_icon")]
    internal static partial int WindowSetIcon(
        nint window, [In] uint[]? bgraPixels, int width, int height);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_topmost")]
    internal static partial int WindowSetTopmost(nint window, int topmost);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_enabled")]
    internal static partial int WindowSetEnabled(nint window, int enabled);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_opacity")]
    internal static partial int WindowSetOpacity(nint window, double opacity);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_show_in_taskbar")]
    internal static partial int WindowSetShowInTaskbar(nint window, int showInTaskbar);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_resizable")]
    internal static partial int WindowSetResizable(nint window, int resizable);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_decorated")]
    internal static partial int WindowSetDecorated(nint window, int decorated);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_set_owner")]
    internal static partial int WindowSetOwner(nint window, nint ownerNativeHandle);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_activate")]
    internal static partial int WindowActivate(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_apple_window_set_keyboard_focus")]
    internal static partial int AppleWindowSetKeyboardFocus(nint window);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_window_show_system_menu")]
    internal static partial int WindowShowSystemMenu(nint window, int x, int y);

    // --- Event Loop ---

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_run_message_loop")]
    internal static partial int PlatformRunMessageLoop();

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_poll_events")]
    internal static partial int PlatformPollEvents();

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_quit")]
    internal static partial void PlatformQuit(int exitCode);

    // --- Dispatcher ---

    [LibraryImport(PlatformLib, EntryPoint = "jalium_dispatcher_create")]
    internal static partial int DispatcherCreate(out nint dispatcher);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_dispatcher_destroy")]
    internal static partial void DispatcherDestroy(nint dispatcher);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_dispatcher_wake")]
    internal static partial void DispatcherWake(nint dispatcher);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_dispatcher_set_callback")]
    internal static partial void DispatcherSetCallback(nint dispatcher, nint callback, nint userData);

    // --- Timer ---

    [LibraryImport(PlatformLib, EntryPoint = "jalium_timer_create")]
    internal static partial int TimerCreate(out nint timer);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_timer_destroy")]
    internal static partial void TimerDestroy(nint timer);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_timer_arm")]
    internal static partial void TimerArm(nint timer, long intervalMicroseconds);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_timer_arm_repeating")]
    internal static partial void TimerArmRepeating(nint timer, long intervalMicroseconds);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_timer_disarm")]
    internal static partial void TimerDisarm(nint timer);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_timer_set_callback")]
    internal static partial void TimerSetCallback(nint timer, nint callback, nint userData);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_timer_wait")]
    internal static partial int TimerWait(nint timer, uint timeoutMs);

    // --- DPI ---

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_get_system_dpi_scale")]
    internal static partial float PlatformGetSystemDpiScale();

    // --- Input ---

    [LibraryImport(PlatformLib, EntryPoint = "jalium_input_get_key_state")]
    internal static partial short InputGetKeyState(int virtualKey);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_input_get_touch_capabilities")]
    internal static partial int InputGetTouchCapabilities(
        out int touchPresent,
        out int maxContacts);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_input_get_pointing_capabilities")]
    internal static partial JaliumResult InputGetPointingCapabilities(out int capabilities);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_input_get_cursor_pos")]
    internal static partial JaliumResult InputGetCursorPos(out float x, out float y);

    // --- Drag and Drop ---

    [LibraryImport(PlatformLib, EntryPoint = "jalium_drag_set_effect")]
    internal static partial void DragSetEffect(nint window, ulong sessionId, uint effect);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_drag_begin")]
    internal static partial int DragBegin(
        nint window, nint items, uint itemCount, uint allowedEffects,
        out uint performedEffect);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_drag_begin_ex")]
    internal static partial int DragBeginEx(
        nint window, nint items, uint itemCount, uint allowedEffects,
        nint feedbackCallback, nint queryContinueCallback, nint callbackUserData,
        out uint performedEffect);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_drag_begin_with_image")]
    internal static partial int DragBeginWithImage(
        nint window, nint items, uint itemCount, uint allowedEffects,
        nint feedbackCallback, nint queryContinueCallback, nint callbackUserData,
        nint dragImage, out uint performedEffect);

    // --- Clipboard ---

    [LibraryImport(PlatformLib, EntryPoint = "jalium_apple_drag_get_data", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int AppleDragGetData(nint window, ulong sessionId, string mimeType, out nint data, out uint dataSize);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_apple_drag_get_source")]
    internal static partial nint AppleDragGetSource(nint window, ulong sessionId);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_clipboard_get_text")]
    internal static partial int ClipboardGetText(out nint text);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_clipboard_set_text", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int ClipboardSetText(string text);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_clipboard_get_formats")]
    internal static partial int ClipboardGetFormats(out nint mimeTypes);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_clipboard_get_data", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ClipboardGetData(string mimeType, out nint data, out uint dataSize);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_clipboard_set_data")]
    internal static partial int ClipboardSetData(nint items, uint itemCount);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_clipboard_clear")]
    internal static partial int ClipboardClear();

    [LibraryImport(PlatformLib, EntryPoint = "jalium_platform_free")]
    internal static partial void PlatformFree(nint ptr);

    // --- Android-specific ---

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_set_native_window")]
    internal static partial void AndroidSetNativeWindow(nint nativeWindow, int width, int height);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_set_density")]
    internal static partial void AndroidSetDensity(float density);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_set_refresh_rate")]
    internal static partial void AndroidSetRefreshRate(int refreshRate);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_on_pause")]
    internal static partial void AndroidOnPause();

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_on_resume")]
    internal static partial void AndroidOnResume();

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_on_destroy")]
    internal static partial void AndroidOnDestroy();

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_on_low_memory")]
    internal static partial void AndroidOnLowMemory();

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_set_jni_env")]
    internal static partial void AndroidSetJniEnv(nint javaVM, nint activity);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_set_safe_area_insets")]
    internal static partial void AndroidSetSafeAreaInsets(float top, float bottom, float left, float right);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_set_keyboard_visible")]
    internal static partial void AndroidSetKeyboardVisible(int visible, int heightPx);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_set_orientation")]
    internal static partial void AndroidSetOrientation(int orientation);

    // Input injection (called from managed Activity touch/key overrides)
    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_inject_touch")]
    internal static partial void AndroidInjectTouch(
        int pointerId, float x, float y, float pressure,
        int action, int pointerType, int modifiers, long eventTimeMillis);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_inject_key")]
    internal static partial void AndroidInjectKey(
        int androidKeyCode, int scanCode,
        int action, int metaState, int repeatCount);

    [LibraryImport(PlatformLib, EntryPoint = "jalium_android_inject_char")]
    internal static partial void AndroidInjectChar(uint codepoint);

    #endregion
}

/// <summary>
/// Window creation parameters for the platform library.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativePlatformWindowParams
{
    public nint Title;    // const uint16_t* (null-terminated UTF-16)
    public int X;
    public int Y;
    public int Width;
    public int Height;
    public uint Style;
    public nint ParentHandle;
}

/// <summary>One UTF-8 MIME representation passed to the native drag source.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeDragDataItem
{
    public nint MimeType;
    public nint Data;
    public uint DataSize;
}

/// <summary>Straight-alpha BGRA32 image shown by a native drag source.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeDragImage
{
    public nint BgraPixels;
    public uint Width;
    public uint Height;
    public uint Stride;
    public int HotspotX;
    public int HotspotY;
}
