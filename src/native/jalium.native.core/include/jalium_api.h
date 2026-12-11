#pragma once

#include "jalium_types.h"

// Platform-specific export macros
#ifdef _WIN32
    #if defined(JALIUM_STATIC)
        #define JALIUM_API
    #elif defined(JALIUM_EXPORTS)
        #define JALIUM_API __declspec(dllexport)
    #else
        #define JALIUM_API __declspec(dllimport)
    #endif
#else
    #define JALIUM_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

#ifdef _WIN32
/// Copies the shaped outline of a UTF-16 text run as SVG path data. Coordinates
/// use a top-left text layout origin; baseline is returned separately. The
/// result includes its trailing NUL, or zero if the outline is unavailable.
/// A null buffer/zero capacity queries the required byte count.
/// Available from jalium.native.core on Windows.
JALIUM_API int32_t jalium_text_copy_outline_path(
    const uint16_t* text, uint32_t text_length,
    const uint16_t* family, uint32_t family_length,
    float font_size, int32_t font_weight, int32_t font_style,
    float* width, float* baseline, char* buffer, int32_t buffer_size);
#endif

// ============================================================================
// Context Management
// ============================================================================

/// Creates a new Jalium rendering context with the specified backend.
/// @param backend The rendering backend to use.
/// @return A handle to the created context, or nullptr on failure.
JALIUM_API JaliumContext* jalium_context_create(JaliumBackend backend);

/// Creates a private Software rasterizer, independent of window backend overrides.
JALIUM_API JaliumContext* jalium_context_create_rasterizer(void);

/// Creates a windowless framebuffer. Supported by Software contexts only.
JALIUM_API JaliumRenderTarget* jalium_render_target_create_offscreen(
    JaliumContext* ctx, int32_t width, int32_t height);

/// Sets the GPU adapter preference on a context before initialization.
/// Must be called before any render target is created on this context.
/// @param ctx The context.
/// @param gpuPreference GPU adapter preference.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_context_set_gpu_preference(
    JaliumContext* ctx,
    JaliumGpuPreference gpuPreference);

/// Prepares the backend's GPU device and queue without creating window or text resources.
/// May run concurrently with first use. The caller must keep the context alive until return.
/// Automatic monitor-based adapter selection may defer preparation until a window is known.
/// @return JALIUM_OK if prepared; other results leave normal first use available for retry.
JALIUM_API JaliumResult jalium_context_prewarm_device(JaliumContext* ctx);

/// Destroys a Jalium rendering context and releases all associated resources.
/// @param ctx The context to destroy.
JALIUM_API void jalium_context_destroy(JaliumContext* ctx);

/// Gets the backend type of a context.
/// @param ctx The context.
/// @return The backend type.
JALIUM_API JaliumBackend jalium_context_get_backend(JaliumContext* ctx);

/// Gets the last error code.
/// @param ctx The context.
/// @return The error code, or JALIUM_OK if no error.
JALIUM_API JaliumResult jalium_context_get_last_error(JaliumContext* ctx);

/// Gets the last error message.
/// @param ctx The context.
/// @return The error message, or nullptr if no error.
JALIUM_API const wchar_t* jalium_context_get_error_message(JaliumContext* ctx);

/// Checks if the GPU device is still operational.
/// @param ctx The context.
/// @return 0 if OK, non-zero if device lost.
JALIUM_API JaliumResult jalium_context_check_device_status(JaliumContext* ctx);

/// Gets information about the GPU adapter selected by this context.
/// @param ctx The context.
/// @param info Output structure to receive adapter information.
/// @return JALIUM_OK on success, or an error code.
JALIUM_API JaliumResult jalium_context_get_adapter_info(
    JaliumContext* ctx,
    JaliumAdapterInfo* info);

/// Returns the render target's current swap chain present configuration
/// (SwapEffect / tearing / frame-latency-waitable / max latency / composition).
/// Useful for diagnosing why a render path is slow — e.g. flip 退化到 BLT，
/// 或 frame-latency-waitable 因为驱动拒绝被静默禁用。
/// @param rt The render target.
/// @param info Output structure to receive present information.
/// @return JALIUM_OK on success, NOT_SUPPORTED if backend doesn't implement.
JALIUM_API JaliumResult jalium_render_target_get_present_info(
    JaliumRenderTarget* rt,
    JaliumPresentInfo* info);

// ============================================================================
// Rendering Engine Selection (Hot-Switchable)
// ============================================================================

/// Gets the active rendering engine for a render target.
/// @param rt The render target.
/// @return The active rendering engine.
JALIUM_API JaliumRenderingEngine jalium_render_target_get_engine(JaliumRenderTarget* rt);

/// Sets the rendering engine for a render target (hot-switch).
/// The switch takes effect at the next BeginDraw().
/// @param rt The render target.
/// @param engine The rendering engine to use.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_render_target_set_engine(
    JaliumRenderTarget* rt,
    JaliumRenderingEngine engine);

/// Sets the default rendering engine for new render targets created on this context.
/// @param ctx The context.
/// @param engine The default rendering engine.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_context_set_default_engine(
    JaliumContext* ctx,
    JaliumRenderingEngine engine);

/// Gets the default rendering engine for a context.
/// @param ctx The context.
/// @return The default rendering engine.
JALIUM_API JaliumRenderingEngine jalium_context_get_default_engine(JaliumContext* ctx);

// ============================================================================
// GPU Diagnostics
// ============================================================================

/// Snapshots the GPU resource usage for a render target.
/// Safe to call from the UI thread immediately after end_draw. Zero-fills and
/// returns an error if the backend does not implement the query.
/// @param rt The render target.
/// @param out Output structure to receive the stats.
/// @return JALIUM_OK on success, JALIUM_ERROR_NOT_SUPPORTED if unimplemented.
JALIUM_API JaliumResult jalium_render_target_query_gpu_stats(
    JaliumRenderTarget* rt,
    JaliumGpuStats* out);

/// Reads back per-frame GPU timing collected from hardware timestamp queries
/// on the graphics queue. The numbers are for the *previous* frame — the
/// readback resource is populated when the next BeginFrame observes the
/// fence as completed. Backends that do not implement timestamp queries
/// zero-fill the struct and return JALIUM_ERROR_NOT_SUPPORTED; managed
/// callers treat that as "no breakdown available".
/// @param rt The render target.
/// @param out Output structure to receive the timing breakdown.
/// @return JALIUM_OK on success, JALIUM_ERROR_NOT_SUPPORTED if unimplemented.
JALIUM_API JaliumResult jalium_render_target_query_gpu_timing(
    JaliumRenderTarget* rt,
    JaliumGpuTimingStats* out);

/// Waits until work submitted by the most recent end_draw has completed.
/// Intended for diagnostics and deterministic benchmarks; normal rendering
/// should rely on backend frame pacing instead of serializing every frame.
JALIUM_API JaliumResult jalium_render_target_wait_for_completion(
    JaliumRenderTarget* rt);

/// Returns the OS HANDLE (as intptr_t) used by this render target's swap
/// chain as its frame-latency waitable. Callers wait on the handle from
/// a background thread to drive vsync-aligned rendering; the handle stays
/// owned by the backend (do NOT close it). Returns 0 when the backend
/// has no waitable (older platforms, non-D3D12 backends, or swap chain
/// created without FRAME_LATENCY_WAITABLE_OBJECT flag).
/// @param rt The render target.
/// @return The waitable HANDLE cast to intptr_t, or 0 if none.
JALIUM_API intptr_t jalium_render_target_get_frame_latency_waitable(
    JaliumRenderTarget* rt);

/// Predicts whether jalium_render_target_resize to (width, height) preserves
/// the swap chain's pending presents — i.e. whether retire signals that have
/// not fired yet stay paired with the presents that are queued. Returns 1 only
/// when the backend guarantees that pending presents survive; 0 when the resize
/// rebuilds the swap chain or restarts the present queue, or when
/// the backend cannot answer. Callers must treat 0 as invalidating: drop any
/// present-completion bookkeeping before performing the resize.
/// @param rt The render target.
/// @param width Requested resize width, in pixels.
/// @param height Requested resize height, in pixels.
/// @return 1 when pending presents survive the resize, 0 otherwise.
JALIUM_API int jalium_render_target_resize_preserves_pending_presents(
    JaliumRenderTarget* rt,
    int width,
    int height);

/// Asks the render target's backend to drop any reusable GPU / CPU caches it
/// has accumulated (path tessellation results, rasterized text bitmaps, glyph
/// atlas pages, gradient stops, etc). Invoked by the managed-side idle
/// reclaimer when the app has been quiet long enough that holding the caches
/// is no longer worth the memory; backends rebuild on demand on the next
/// frame that needs them.
///
/// Safe to call from the UI thread between frames. Backends that need to
/// touch GPU resources still in use by an in-flight frame are responsible for
/// deferring the destroy through their own frame-fence machinery. Returns
/// JALIUM_OK even if the backend has nothing to reclaim — the call is a hint,
/// not a contract.
/// @param rt The render target.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_render_target_reclaim_idle_resources(
    JaliumRenderTarget* rt);

/// Losslessly compacts an idle CPU framebuffer when its bottom rows are one
/// identical BGRA8 colour and releasing the dense storage saves at least one
/// MiB. GPU render targets and CPU backends without this optional capability
/// treat the call as a successful no-op. The call is valid only between frames
/// and while no offscreen capture is active.
/// @param rt The render target.
/// @return JALIUM_OK on success/no-op, JALIUM_ERROR_INVALID_STATE while drawing
/// or capturing, or JALIUM_ERROR_OUT_OF_MEMORY if candidate allocation failed.
JALIUM_API JaliumResult jalium_render_target_compact_idle_framebuffer_storage(
    JaliumRenderTarget* rt);

/// Reports the bytes currently owned by the main CPU framebuffer allocation.
/// This is allocation capacity, not logical pixel area, and reflects either the
/// dense BGRA buffer or its lossless idle representation. The output is always
/// zeroed on failure. GPU backends return JALIUM_ERROR_NOT_SUPPORTED.
/// @param rt The render target.
/// @param out_bytes Receives retained allocation bytes.
JALIUM_API JaliumResult jalium_render_target_query_main_framebuffer_owned_bytes(
    JaliumRenderTarget* rt,
    uint64_t* out_bytes);

// ============================================================================
// Back-Buffer Readback (backend parity verification)
// ============================================================================

/// Arms a one-shot back-buffer readback: the render target's NEXT end_draw
/// copies the finished back buffer to a CPU-readable staging resource right
/// before Present (riding the frame's own command stream, so requesting a
/// readback never stalls the pipeline). Pair with
/// jalium_render_target_fetch_readback after that end_draw returns.
/// @param rt The render target.
/// @return JALIUM_OK when latched; JALIUM_ERROR_NOT_SUPPORTED when the
/// backend has no readback implementation (e.g. Vulkan until its capture
/// path lands) — callers treat that as "no comparison data available".
JALIUM_API JaliumResult jalium_render_target_request_readback(
    JaliumRenderTarget* rt);

/// Fetches the pixels captured by the end_draw that consumed the last
/// request_readback. Blocks on the frame's fence until the GPU copy is
/// complete, then writes tightly-packed **BGRA8** rows (byte order B,G,R,A,
/// 4 bytes/pixel, top-down, one row per `buffer_stride` bytes) into
/// `buffer`. Returns the RAW backbuffer bytes converted to BGRA channel
/// order only — no un-premultiply / color conversion (alpha semantics follow
/// the backend's swap-chain mode; opaque-window scenes carry alpha ≈ 1).
/// MUST be called after the capturing end_draw returned — never between
/// begin_draw and end_draw (the copy's fence is signaled by end_draw's
/// submit).
/// Size query: passing buffer == NULL writes only out_width/out_height (the
/// pending capture's dimensions; no fence wait, no copy) and returns
/// JALIUM_OK, so callers can size the buffer race-free before fetching.
/// @param rt The render target.
/// @param buffer Destination pixel buffer (>= out_height rows of out_width*4
/// bytes), or NULL to query the capture dimensions only.
/// @param buffer_stride Bytes between two destination rows (>= out_width*4).
/// @param out_width Receives the captured width in pixels.
/// @param out_height Receives the captured height in pixels.
/// @return JALIUM_OK on success; JALIUM_ERROR_INVALID_STATE when no
/// completed readback exists; JALIUM_ERROR_INVALID_ARGUMENT for a short
/// stride; JALIUM_ERROR_NOT_SUPPORTED when unimplemented by the backend.
JALIUM_API JaliumResult jalium_render_target_fetch_readback(
    JaliumRenderTarget* rt,
    uint8_t* buffer,
    uint32_t buffer_stride,
    int32_t* out_width,
    int32_t* out_height);

// ============================================================================
// Render Target Management
// ============================================================================

/// Creates a render target for a window handle.
/// @param ctx The rendering context.
/// @param hwnd The native window handle (HWND on Windows).
/// @param width The width in pixels.
/// @param height The height in pixels.
/// @return A handle to the created render target, or nullptr on failure.
JALIUM_API JaliumRenderTarget* jalium_render_target_create_for_hwnd(
    JaliumContext* ctx,
    void* hwnd,
    int32_t width,
    int32_t height
);

/// Creates a render target with composition swap chain for per-pixel alpha transparency.
/// Uses CreateSwapChainForComposition + DirectComposition (WinUI 3 / Avalonia style).
/// The window must have WS_EX_NOREDIRECTIONBITMAP extended style.
/// @param ctx The rendering context.
/// @param hwnd The native window handle (HWND on Windows).
/// @param width The width in pixels.
/// @param height The height in pixels.
/// @return A handle to the created render target, or nullptr on failure.
JALIUM_API JaliumRenderTarget* jalium_render_target_create_for_composition(
    JaliumContext* ctx,
    void* hwnd,
    int32_t width,
    int32_t height
);

/// Creates a render target from a platform-neutral surface descriptor.
/// @param ctx The rendering context.
/// @param surface The platform-native surface descriptor.
/// @param width The width in pixels.
/// @param height The height in pixels.
/// @return A handle to the created render target, or nullptr on failure.
JALIUM_API JaliumRenderTarget* jalium_render_target_create_for_surface(
    JaliumContext* ctx,
    const JaliumSurfaceDescriptor* surface,
    int32_t width,
    int32_t height
);

/// Creates a composition-capable render target from a platform-neutral surface descriptor.
JALIUM_API JaliumRenderTarget* jalium_render_target_create_for_composition_surface(
    JaliumContext* ctx,
    const JaliumSurfaceDescriptor* surface,
    int32_t width,
    int32_t height
);

/// Destroys a render target.
/// @param rt The render target to destroy.
JALIUM_API void jalium_render_target_destroy(JaliumRenderTarget* rt);

/// Resizes a render target.
/// @param rt The render target.
/// @param width The new width in pixels.
/// @param height The new height in pixels.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_render_target_resize(JaliumRenderTarget* rt, int32_t width, int32_t height);

/// Begins a drawing session on the render target.
/// @param rt The render target.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_render_target_begin_draw(JaliumRenderTarget* rt);

/// Ends a drawing session and presents the result.
/// @param rt The render target.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_render_target_end_draw(JaliumRenderTarget* rt);

/// Clears the render target with a color.
/// @param rt The render target.
/// @param r Red component (0.0 - 1.0).
/// @param g Green component (0.0 - 1.0).
/// @param b Blue component (0.0 - 1.0).
/// @param a Alpha component (0.0 - 1.0).
JALIUM_API void jalium_render_target_clear(JaliumRenderTarget* rt, float r, float g, float b, float a);

/// Sets whether VSync is enabled for the render target.
/// When disabled, Present returns immediately for faster frame updates during resize.
/// @param rt The render target.
/// @param enabled 1 to enable VSync, 0 to disable.
JALIUM_API void jalium_render_target_set_vsync(JaliumRenderTarget* rt, int32_t enabled);

/// Hands present pacing to the caller. While enabled, BeginDraw skips the
/// swap-chain frame-latency waitable wait (the caller owns and consumes the
/// HANDLE from jalium_render_target_get_frame_latency_waitable) and Present
/// uses sync interval 0 so it never blocks on the compositor. Backends
/// without a frame-latency waitable ignore the call.
/// @param rt The render target.
/// @param enabled 1 to enable external pacing, 0 to restore internal pacing.
JALIUM_API void jalium_render_target_set_external_present_pacing(JaliumRenderTarget* rt, int32_t enabled);

/// Sets the multisample count used by analytic path rendering.
/// @param rt The render target.
/// @param sampleCount Requested sample count. Backends clamp unsupported values.
JALIUM_API void jalium_render_target_set_path_msaa(JaliumRenderTarget* rt, uint32_t sampleCount);

// Test-only render-target diagnostics. Side-effecting hooks are inert unless
// JALIUM_DEBUG_DEVICE_REMOVE=1; read-only hooks remain available to harnesses.
JALIUM_API int32_t jalium_render_target_debug_remove_device(JaliumRenderTarget* rt);
JALIUM_API int32_t jalium_render_target_debug_retained_destroy_counts(
    JaliumRenderTarget* rt,
    uint64_t* orphaned,
    uint64_t* graveyard);
JALIUM_API uint64_t jalium_render_target_debug_device_pointer(JaliumRenderTarget* rt);
JALIUM_API int32_t jalium_render_target_debug_in_offscreen_capture(JaliumRenderTarget* rt);
JALIUM_API int32_t jalium_render_target_debug_force_leaked_command_list_resize(
    JaliumRenderTarget* rt,
    int32_t width,
    int32_t height,
    int32_t* out_list_closed);
JALIUM_API int32_t jalium_render_target_debug_force_vello_output_orphan(
    JaliumRenderTarget* rt,
    int32_t* out_alive);

/// Sets the DPI for the render target.
/// Updates D2D context so DIP coordinates are correctly mapped to physical pixels.
/// @param rt The render target.
/// @param dpiX Horizontal DPI (96 = 100% scaling).
/// @param dpiY Vertical DPI (96 = 100% scaling).
JALIUM_API void jalium_render_target_set_dpi(JaliumRenderTarget* rt, float dpiX, float dpiY);

// ============================================================================
// Dirty Rect Management
// ============================================================================

/// Adds a dirty rectangle for partial rendering optimization.
/// @param rt The render target.
/// @param x X coordinate.
/// @param y Y coordinate.
/// @param width Width.
/// @param height Height.
JALIUM_API void jalium_render_target_add_dirty_rect(JaliumRenderTarget* rt, float x, float y, float width, float height);

/// Marks the entire render target as needing full redraw.
/// @param rt The render target.
JALIUM_API void jalium_render_target_set_full_invalidation(JaliumRenderTarget* rt);

/// Retained GPU layer API (damage-driven composited-animation fast path).
/// Realize a content-clean subtree into a persistent offscreen texture once,
/// then composite it as a transformed/opacity quad each frame. Backends without
/// offscreen-RT capture return unsupported (0 / null) so callers fall back.
JALIUM_API int   jalium_render_target_supports_retained_layers(JaliumRenderTarget* rt);
JALIUM_API void* jalium_render_target_realize_layer_begin(JaliumRenderTarget* rt, void* existingLayer, float x, float y, float w, float h);
JALIUM_API void  jalium_render_target_realize_layer_end(JaliumRenderTarget* rt, void* layer);
JALIUM_API void  jalium_render_target_composite_layer(JaliumRenderTarget* rt, void* layer, float x, float y, float w, float h, float opacity);
JALIUM_API void  jalium_render_target_destroy_retained_layer(JaliumRenderTarget* rt, void* layer);

/// Returns whether the render target supports partial redraw + dirty-rect presentation.
/// Returns 1 when partial presentation is supported, otherwise 0.
JALIUM_API int32_t jalium_render_target_supports_partial_presentation(JaliumRenderTarget* rt);

/// Creates a composition visual node for embedding external content (e.g. WebView).
/// On Windows this returns an IUnknown* pointer in visual_out.
/// Caller must eventually destroy it via jalium_render_target_destroy_webview_visual.
/// @param rt The render target.
/// @param visual_out Output visual pointer.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_render_target_create_webview_visual(
    JaliumRenderTarget* rt,
    void** visual_out);

/// Destroys a composition visual previously created by jalium_render_target_create_webview_visual.
/// @param rt The render target.
/// @param visual The visual pointer to destroy.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_render_target_destroy_webview_visual(
    JaliumRenderTarget* rt,
    void* visual);

/// Updates the placement and clip rectangle of a composition visual previously created
/// by jalium_render_target_create_webview_visual.
/// @param rt The render target.
/// @param visual The visual pointer to update.
/// @param x Left coordinate in composition space.
/// @param y Top coordinate in composition space.
/// @param width Visible width.
/// @param height Visible height.
/// @param content_offset_x Content X offset inside the clipped host region.
/// @param content_offset_y Content Y offset inside the clipped host region.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_render_target_set_webview_visual_placement(
    JaliumRenderTarget* rt,
    void* visual,
    int32_t x,
    int32_t y,
    int32_t width,
    int32_t height,
    int32_t content_offset_x,
    int32_t content_offset_y);

/// Off-thread animation probe (Increment 1 — architecture hard gate). Creates a
/// child composition visual filled with a solid color and bound to an autonomous
/// IDCompositionAnimation on its offset, then Commits ONCE. DWM then drives the
/// offset at vblank with NO further app-side present/commit — proving the WPF
/// independent-animation primitive self-drives on the host GPU. Only the D3D12
/// composition backend implements it; otherwise returns JALIUM_ERROR_NOT_SUPPORTED.
/// @param rt The render target (must be a composition render target).
/// @param x Left coordinate (composition space, physical px).
/// @param y Top coordinate (composition space, physical px).
/// @param width Content width in physical px.
/// @param height Content height in physical px.
/// @param travel_px Total travel distance along the animated axis in physical px.
/// @param period_sec One-way travel time in seconds (matches the bar's speed).
/// @param color_argb Solid fill color, 0xAARRGGBB (straight alpha; premultiplied internally).
/// @param vertical Non-zero animates Y instead of X.
/// @param visual_out Output visual pointer (pass to jalium_render_target_destroy_anim_probe).
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_render_target_create_anim_probe(
    JaliumRenderTarget* rt,
    int32_t x,
    int32_t y,
    int32_t width,
    int32_t height,
    float travel_px,
    float period_sec,
    uint32_t color_argb,
    int32_t vertical,
    void** visual_out);

/// Destroys an animation probe visual previously created by
/// jalium_render_target_create_anim_probe.
/// @param rt The render target.
/// @param visual The visual pointer to destroy.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_render_target_destroy_anim_probe(
    JaliumRenderTarget* rt,
    void* visual);

// ============================================================================
// Drawing Commands
// ============================================================================

/// Draws a filled rectangle.
/// @param rt The render target.
/// @param x The x coordinate.
/// @param y The y coordinate.
/// @param width The width.
/// @param height The height.
/// @param brush The brush to fill with.
JALIUM_API void jalium_draw_fill_rectangle(
    JaliumRenderTarget* rt,
    float x, float y, float width, float height,
    JaliumBrush* brush
);

/// Draws a rectangle outline.
/// @param rt The render target.
/// @param x The x coordinate.
/// @param y The y coordinate.
/// @param width The width.
/// @param height The height.
/// @param brush The brush for the outline.
/// @param strokeWidth The stroke width.
JALIUM_API void jalium_draw_rectangle(
    JaliumRenderTarget* rt,
    float x, float y, float width, float height,
    JaliumBrush* brush,
    float strokeWidth
);

/// Draws a filled ellipse.
/// @param rt The render target.
/// @param centerX The center x coordinate.
/// @param centerY The center y coordinate.
/// @param radiusX The x radius.
/// @param radiusY The y radius.
/// @param brush The brush to fill with.
JALIUM_API void jalium_draw_fill_ellipse(
    JaliumRenderTarget* rt,
    float centerX, float centerY, float radiusX, float radiusY,
    JaliumBrush* brush
);

/// Draws a batch of filled ellipses with per-ellipse color.
/// Each ellipse is 5 floats: [cx, cy, rx, ry, colorRGBA_packed_as_float].
/// Eliminates per-call P/Invoke overhead for particle brushes.
/// @param rt The render target.
/// @param data Array of ellipse data (5 floats per ellipse).
/// @param count Number of ellipses.
JALIUM_API void jalium_fill_ellipse_batch(
    JaliumRenderTarget* rt,
    const float* data,
    uint32_t count
);

/// Draws an ellipse outline.
/// @param rt The render target.
/// @param centerX The center x coordinate.
/// @param centerY The center y coordinate.
/// @param radiusX The x radius.
/// @param radiusY The y radius.
/// @param brush The brush for the outline.
/// @param strokeWidth The stroke width.
JALIUM_API void jalium_draw_ellipse(
    JaliumRenderTarget* rt,
    float centerX, float centerY, float radiusX, float radiusY,
    JaliumBrush* brush,
    float strokeWidth
);

/// Draws a line.
/// @param rt The render target.
/// @param x1 The start x coordinate.
/// @param y1 The start y coordinate.
/// @param x2 The end x coordinate.
/// @param y2 The end y coordinate.
/// @param brush The brush for the line.
/// @param strokeWidth The stroke width.
JALIUM_API void jalium_draw_line(
    JaliumRenderTarget* rt,
    float x1, float y1, float x2, float y2,
    JaliumBrush* brush,
    float strokeWidth
);

/// Fills a polygon. fillRule: 0 = EvenOdd, 1 = Nonzero.
JALIUM_API void jalium_fill_polygon(JaliumRenderTarget* rt, const float* points,
    uint32_t pointCount, JaliumBrush* brush, int32_t fillRule);
JALIUM_API void jalium_draw_polygon(JaliumRenderTarget* rt, const float* points,
    uint32_t pointCount, JaliumBrush* brush, float strokeWidth, int32_t closed,
    int32_t lineJoin, float miterLimit);

/// Path commands are float streams: Line [0,x,y], Cubic [1,c1x,c1y,c2x,c2y,x,y],
/// Move [2,x,y], Quadratic [3,cx,cy,x,y], Arc [4,x,y,rx,ry,rotation,large,sweep],
/// Close [5]. Open contours close implicitly for filling, never for stroking.
/// Metal stroke metadata: Flags [6,bits] applies to the next segment (1 =
/// stroked, 2 = smooth join); Caps [7,start,end,dash] applies to the current
/// contour (0 = Flat, 1 = Square, 2 = Round, 3 = Triangle). Fill ignores metadata.
/// Edge [8,mode] selects Metal fill/clip coverage (1 = Aliased, 2 = Antialiased).
/// edgeMode: -1 = backend default, 1 = Aliased, 2 = Antialiased.
JALIUM_API void jalium_fill_path(JaliumRenderTarget* rt, float startX, float startY,
    const float* commands, uint32_t commandLength, JaliumBrush* brush,
    int32_t fillRule, int32_t edgeMode);
JALIUM_API void jalium_stroke_path(JaliumRenderTarget* rt, float startX, float startY,
    const float* commands, uint32_t commandLength, JaliumBrush* brush,
    float strokeWidth, int32_t closed, int32_t lineJoin, float miterLimit,
    int32_t lineCap, const float* dashPattern, uint32_t dashCount,
    float dashOffset, int32_t edgeMode);
JALIUM_API void jalium_fill_path_at(JaliumRenderTarget* rt, float offsetX, float offsetY,
    float startX, float startY, const float* commands, uint32_t commandLength,
    JaliumBrush* brush, int32_t fillRule, int32_t edgeMode);
JALIUM_API void jalium_stroke_path_at(JaliumRenderTarget* rt, float offsetX, float offsetY,
    float startX, float startY, const float* commands, uint32_t commandLength,
    JaliumBrush* brush, float strokeWidth, int32_t closed, int32_t lineJoin,
    float miterLimit, int32_t lineCap, const float* dashPattern, uint32_t dashCount,
    float dashOffset, int32_t edgeMode);

/// Select shaped glyph clusters for subsequent text draws on this target.
/// mode: 0 = reset (count must be zero), 1 = include, 2 = exclude. Each pair
/// is (UTF-16 start, length). Empty include draws no glyphs. At most 4096 pairs.
/// Unsupported backends return JALIUM_ERROR_NOT_SUPPORTED without changing state.
JALIUM_API JaliumResult jalium_render_target_set_text_glyph_ranges(
    JaliumRenderTarget* rt, const uint32_t* pairs, uint32_t count, int32_t mode);

/// Draws text.
/// @param rt The render target.
/// @param text The text to draw.
/// @param textLength The length of the text (number of characters).
/// @param format The text format.
/// @param x The x coordinate of the layout box.
/// @param y The y coordinate of the layout box.
/// @param width The width of the layout box.
/// @param height The height of the layout box.
/// @param brush The brush for the text.
JALIUM_API void jalium_draw_text(
    JaliumRenderTarget* rt,
    const wchar_t* text,
    uint32_t textLength,
    JaliumTextFormat* format,
    float x, float y, float width, float height,
    JaliumBrush* brush
);

/// Draws a filled rounded rectangle.
/// @param rt The render target.
/// @param x The x coordinate.
/// @param y The y coordinate.
/// @param width The width.
/// @param height The height.
/// @param radiusX The x radius of the corners.
/// @param radiusY The y radius of the corners.
/// @param brush The brush to fill with.
JALIUM_API void jalium_draw_fill_rounded_rectangle(
    JaliumRenderTarget* rt,
    float x, float y, float width, float height,
    float radiusX, float radiusY,
    JaliumBrush* brush
);

/// Draws a rounded rectangle outline.
/// @param rt The render target.
/// @param x The x coordinate.
/// @param y The y coordinate.
/// @param width The width.
/// @param height The height.
/// @param radiusX The x radius of the corners.
/// @param radiusY The y radius of the corners.
/// @param brush The brush for the outline.
/// @param strokeWidth The stroke width.
JALIUM_API void jalium_draw_rounded_rectangle(
    JaliumRenderTarget* rt,
    float x, float y, float width, float height,
    float radiusX, float radiusY,
    JaliumBrush* brush,
    float strokeWidth
);

/// Draws a filled rounded rectangle with per-corner radii.
JALIUM_API void jalium_fill_per_corner_rounded_rectangle(
    JaliumRenderTarget* rt,
    float x, float y, float width, float height,
    float tl, float tr, float br, float bl,
    JaliumBrush* brush
);

/// Draws a rounded rectangle outline with per-corner radii.
JALIUM_API void jalium_draw_per_corner_rounded_rectangle(
    JaliumRenderTarget* rt,
    float x, float y, float width, float height,
    float tl, float tr, float br, float bl,
    JaliumBrush* brush,
    float strokeWidth
);

// ============================================================================
// Transform Stack
// ============================================================================

/// Pushes a transform matrix onto the stack.
/// @param rt The render target.
/// @param matrix The 3x2 transform matrix (column-major, 6 floats).
JALIUM_API void jalium_push_transform(JaliumRenderTarget* rt, const float* matrix);

/// Pops the top transform from the stack.
/// @param rt The render target.
JALIUM_API void jalium_pop_transform(JaliumRenderTarget* rt);

/// Pushes a clip rectangle onto the stack.
/// @param rt The render target.
/// @param x The x coordinate.
/// @param y The y coordinate.
/// @param width The width.
/// @param height The height.
JALIUM_API void jalium_push_clip(JaliumRenderTarget* rt, float x, float y, float width, float height);

/// Pushes a clip rectangle with ALIASED anti-aliasing (hard pixel boundary).
/// Used for dirty region clips where semi-transparent edges cause artifacts.
/// @param rt The render target.
/// @param x The x coordinate.
/// @param y The y coordinate.
/// @param width The width.
/// @param height The height.
JALIUM_API void jalium_push_clip_aliased(JaliumRenderTarget* rt, float x, float y, float width, float height);

/// Pushes a rounded rectangle clip onto the stack using a geometry mask layer.
/// @param rt The render target.
/// @param x The x coordinate.
/// @param y The y coordinate.
/// @param width The width.
/// @param height The height.
/// @param rx The x radius of the corners.
/// @param ry The y radius of the corners.
JALIUM_API void jalium_push_rounded_rect_clip(JaliumRenderTarget* rt, float x, float y, float width, float height, float rx, float ry);

/// Pushes a two-axis, per-corner clip, including open-edge and transformed
/// contours. On success pop once with jalium_pop_clip. Errors leave the stack
/// unchanged. Older backends return NOT_SUPPORTED without changing their vtable.
JALIUM_API JaliumResult jalium_push_elliptical_rect_clip(
    JaliumRenderTarget* rt, const JaliumEllipticalRectClip* clip);

/// Pushes the union of a path's stroke outlines, including caps and dashes.
/// Pop once with jalium_pop_clip on success. Unsupported backends leave state unchanged.
JALIUM_API JaliumResult jalium_push_stroke_path_clip(JaliumRenderTarget* rt,
    float startX, float startY, const float* commands, uint32_t commandLength,
    float width, int32_t closed, int32_t join, float miter, int32_t cap,
    const float* dash, uint32_t dashCount, float phase, int32_t edgeMode);

/// Pushes a filled path clip using the FillPath command stream and fill rule
/// (0 = even-odd, 1 = nonzero). Pop once with jalium_pop_clip on success.
/// Backends without path clipping return NOT_SUPPORTED without changing state.
JALIUM_API JaliumResult jalium_push_path_clip(
    JaliumRenderTarget* rt, float startX, float startY,
    const float* commands, uint32_t commandLength, int32_t fillRule);

/// Pushes an INVERSE (exclude) rounded rectangle clip onto the stack:
/// subsequent drawing keeps only the area OUTSIDE the rounded rect (the
/// interior is masked away). Backends without inverse-clip support push a
/// balanced no-op clip and draw unmasked. Pop with jalium_pop_clip.
/// @param rt The render target.
/// @param x The x coordinate.
/// @param y The y coordinate.
/// @param width The width.
/// @param height The height.
/// @param rx The x radius of the corners.
/// @param ry The y radius of the corners.
JALIUM_API void jalium_push_rounded_rect_clip_exclude(JaliumRenderTarget* rt, float x, float y, float width, float height, float rx, float ry);

/// Pops the top clip from the stack.
/// @param rt The render target.
JALIUM_API void jalium_pop_clip(JaliumRenderTarget* rt);

/// Punches a transparent rectangular hole in the current render target.
/// @param rt The render target.
/// @param x The x coordinate.
/// @param y The y coordinate.
/// @param width The width.
/// @param height The height.
JALIUM_API void jalium_punch_transparent_rect(JaliumRenderTarget* rt, float x, float y, float width, float height);

/// Pushes an opacity value onto the stack.
/// @param rt The render target.
/// @param opacity The opacity (0.0 - 1.0).
JALIUM_API void jalium_push_opacity(JaliumRenderTarget* rt, float opacity);

/// Pops the top opacity from the stack.
/// @param rt The render target.
JALIUM_API void jalium_pop_opacity(JaliumRenderTarget* rt);

/// Sets the current shape type for SDF rect rendering.
/// @param rt The render target.
/// @param type 0 = RoundedRect (default), 1 = SuperEllipse.
/// @param n SuperEllipse exponent (e.g. 4.0 for squircle).
JALIUM_API void jalium_set_shape_type(JaliumRenderTarget* rt, int type, float n);

// ============================================================================
// Brush Management
// ============================================================================

/// Creates a solid color brush.
/// @param ctx The rendering context.
/// @param r Red component (0.0 - 1.0).
/// @param g Green component (0.0 - 1.0).
/// @param b Blue component (0.0 - 1.0).
/// @param a Alpha component (0.0 - 1.0).
/// @return A handle to the created brush, or nullptr on failure.
JALIUM_API JaliumBrush* jalium_brush_create_solid(JaliumContext* ctx, float r, float g, float b, float a);

/// Creates a linear gradient brush.
/// @param ctx The rendering context.
/// @param startX The start x coordinate.
/// @param startY The start y coordinate.
/// @param endX The end x coordinate.
/// @param endY The end y coordinate.
/// @param stops Array of gradient stops (position, r, g, b, a for each stop).
/// @param stopCount Number of gradient stops.
/// @param extendMode Spread method: 0=Pad, 1=Repeat, 2=Reflect.
/// @return A handle to the created brush, or nullptr on failure.
JALIUM_API JaliumBrush* jalium_brush_create_linear_gradient(
    JaliumContext* ctx,
    float startX, float startY, float endX, float endY,
    const JaliumGradientStop* stops,
    uint32_t stopCount,
    uint32_t extendMode
);

/// Creates a radial gradient brush.
/// @param ctx The rendering context.
/// @param centerX The center x coordinate.
/// @param centerY The center y coordinate.
/// @param radiusX The x radius.
/// @param radiusY The y radius.
/// @param originX The gradient origin x coordinate.
/// @param originY The gradient origin y coordinate.
/// @param stops Array of gradient stops.
/// @param stopCount Number of gradient stops.
/// @param extendMode Spread method: 0=Pad, 1=Repeat, 2=Reflect.
/// @return A handle to the created brush, or nullptr on failure.
JALIUM_API JaliumBrush* jalium_brush_create_radial_gradient(
    JaliumContext* ctx,
    float centerX, float centerY, float radiusX, float radiusY,
    float originX, float originY,
    const JaliumGradientStop* stops,
    uint32_t stopCount,
    uint32_t extendMode
);

/// Selects gradient interpolation: 0=linear-light RGB, 1=encoded sRGB.
/// Stop RGB values remain encoded sRGB; alpha is interpolated independently.
/// Existing factory calls retain their backend's legacy default until selected.
/// Returns NOT_SUPPORTED for a brush/backend without the independent capability.
JALIUM_API JaliumResult jalium_brush_set_color_interpolation_mode(JaliumBrush* brush, uint32_t mode);

/// Maps gradient coordinates into the path's pre-transform user space.
/// Identity preserves factory behavior. Null, non-finite or non-invertible
/// matrices return INVALID_ARGUMENT without changing the prior paint transform.
/// Returns NOT_SUPPORTED when the brush/backend lacks this capability.
JALIUM_API JaliumResult jalium_brush_set_paint_transform(JaliumBrush* brush, const JaliumMatrix* transform);

/// Sets radial circle geometry. Flags: 0=legacy (radius=0), 1=SVG2,
/// 3=SVG2 with an exact zero-radius focus on the end circle (radius=0).
/// 5=SVG2 with an exact tangent circle family (linear parameter equation).
JALIUM_API JaliumResult jalium_brush_set_radial_geometry(JaliumBrush* brush, float focalRadius, uint32_t flags);

/// Destroys a brush.
/// @param brush The brush to destroy.
JALIUM_API void jalium_brush_destroy(JaliumBrush* brush);

// ============================================================================
// Text Format Management
// ============================================================================

/// Creates a text format.
/// @param ctx The rendering context.
/// @param fontFamily The font family name.
/// @param fontSize The font size in DIPs.
/// @param fontWeight The font weight (100-900, 400 = normal, 700 = bold).
/// @param fontStyle The font style (0 = normal, 1 = italic, 2 = oblique).
/// @return A handle to the created text format, or nullptr on failure.
JALIUM_API JaliumTextFormat* jalium_text_format_create(
    JaliumContext* ctx,
    const wchar_t* fontFamily,
    float fontSize,
    int32_t fontWeight,
    int32_t fontStyle
);

/// Creates a width-aware format (percentage of normal design, 100 = normal).
/// Returns nullptr if the backend lacks this optional capability.
JALIUM_API JaliumTextFormat* jalium_text_format_create_with_width(
    JaliumContext* ctx, const wchar_t* fontFamily, float fontSize,
    int32_t fontWeight, int32_t fontStyle, float widthPercentage);

/// Destroys a text format.
/// @param format The text format to destroy.
JALIUM_API void jalium_text_format_destroy(JaliumTextFormat* format);

/// Sets an ordered fallback list of existing formats with the same font size.
/// Font faces and their private data are retained; caller formats may be destroyed.
/// An empty list restores the original font cascade. Unsupported backends return NOT_SUPPORTED.
JALIUM_API JaliumResult jalium_text_format_set_font_fallbacks(JaliumTextFormat* format,
    JaliumTextFormat* const* fallbackFormats, uint32_t count);

/// Sets paragraph direction: 0 = LTR, 1 = RTL, 2 = first-strong/default LTR.
/// Unsupported text formats return NOT_SUPPORTED and keep their prior behavior.
JALIUM_API JaliumResult jalium_text_format_set_direction(JaliumTextFormat* format, int32_t direction);

/// Copies an OpenType feature list. Zero entries restore the font's defaults.
/// At most 16384 entries, four printable ASCII tag characters; unsupported tags
/// are ignored by the font shaper. Existing layouts retain their shaped data.
JALIUM_API JaliumResult jalium_text_format_set_font_features(JaliumTextFormat* format,
    const JaliumFontFeature* features, uint32_t count);

/// Replaces explicit variable-font coordinates, clamping each supported axis to
/// its face range. Unsupported tags are ignored without synthesizing glyphs.
/// Empty input restores pre-variation coordinates; invalid input preserves state.
/// count <= 16384; coordinates must be finite. Older backends return NOT_SUPPORTED.
JALIUM_API JaliumResult jalium_text_format_set_font_variations(JaliumTextFormat* format,
    const JaliumFontVariation* axes, uint32_t count);

/// Atomically replaces explicit axes plus an optical-size policy: 0 keeps the
/// platform policy, 1 selects this format's used size, 2 selects the face default.
/// Explicit opsz has final precedence. Other argument rules match set_font_variations.
JALIUM_API JaliumResult jalium_text_format_set_font_optical_variations(JaliumTextFormat* format,
    const JaliumFontVariation* axes, uint32_t count, uint32_t mode);

/// Sets this face's glyph multiplier and optional line metric ratios.
/// Does not change the CSS nominal size; fallbacks keep their own descriptors.
JALIUM_API JaliumResult jalium_text_format_set_font_face_metrics(JaliumTextFormat* format,
    const JaliumFontFaceMetrics* metrics, float* usedSize);

/// Actual unwrapped glyph ink, relative to the baseline (positive Y down).
JALIUM_API JaliumResult jalium_text_format_get_font_ink_bounds(JaliumTextFormat* format,
    const wchar_t* text, uint32_t length, JaliumTextRangeMetrics* bounds);

/// Per-face font-size-adjust: metric 0 disables; 1=x-height, 2=cap-height,
/// 3=zero width, 4=water width, 5=water height. Aspect is finite and non-negative.
/// Optical mode follows set_font_optical_variations; axes configure implicit
/// system fallback only (explicit faces retain their individual descriptors).
JALIUM_API JaliumResult jalium_text_format_set_font_size_adjust(JaliumTextFormat* format,
    uint32_t metric, double aspect, uint32_t opticalMode, const JaliumFontVariation* axes,
    uint32_t count, float* usedSize);
/// The unadjusted primary face's metric/font-size ratio. Zero means absent.
JALIUM_API JaliumResult jalium_text_format_get_font_aspect_metric(JaliumTextFormat* format,
    uint32_t metric, double* aspect);

/// Queries primary-face GSUB/GPOS feature availability (not glyph substitution).
/// Table mask: 1=GSUB, 2=GPOS, 3=both. Tags use big-endian OpenType values;
/// count is limited to 16384. Empty queries
/// allow null buffers. Older backends return NOT_SUPPORTED.
JALIUM_API JaliumResult jalium_text_format_get_font_feature_support(JaliumTextFormat* format,
    uint32_t tables, const uint32_t* tags, uint32_t count, uint8_t* supported);

/// Semantic CSS caps variant: 0=normal, 1=small, 2=all-small, 3=petite,
/// 4=all-petite, 5=unicase, 6=titling. Language is at most 128 ASCII BCP47
/// characters (letters, digits, hyphens), or empty for the default casing.
/// Copies the semantic request for casing/synthesis; select native OpenType
/// features separately with set_font_features. Older backends return NOT_SUPPORTED.
/// Flags: 1 allows synthesis, 2 supplies an element-level smcp override,
/// 4 enables that override (requires 2). Other bits are invalid.
JALIUM_API JaliumResult jalium_text_format_set_font_caps(JaliumTextFormat* format,
    uint32_t variant, int32_t flags, const char* language, uint32_t languageLength);

/// Unicode context outside the supplied text fragment, reset by set_font_caps.
/// Bits: 1=preceding cased, 2=following cased, 4=after I,
/// 8=after soft-dotted, 16=before dot above, 32=more above.
/// These are Unicode SpecialCasing predicates at the fragment boundaries.
/// Other bits are invalid. Older backends return NOT_SUPPORTED.
JALIUM_API JaliumResult jalium_text_format_set_font_caps_context(JaliumTextFormat* format,
    uint32_t boundaries);

/// Casing operation of a leading combining scalar, obtained from its complete
/// logical paragraph. 0=none, 1=synthetic uppercase, 2=native-smcp lowercase.
/// Reset by set_font_caps. This does not change Unicode boundary flag meanings.
JALIUM_API JaliumResult jalium_text_format_set_font_caps_continuation(JaliumTextFormat* format,
    uint32_t operation);

// Per-source vertical typography: 0 mixed, 1 upright, 2 sideways.
// Parent baseline context: 0 central, 1 alphabetic.
// Consumed by vertical paragraphs; horizontal typography is unaffected.
JALIUM_API JaliumResult jalium_text_format_set_orientation(JaliumTextFormat* format, int32_t orientation, int32_t baseline);

/// Emoji presentation: 0=normal, 1=text, 2=emoji, 3=Unicode default.
/// after: authored selector following the fragment, 0=none, 1=VS15, 2=VS16.
JALIUM_API JaliumResult jalium_text_format_set_font_emoji(JaliumTextFormat* format,
    uint32_t variant, uint32_t after);

/// Semantic position: 0=normal, 1=sub, 2=super. Flags: bit 0 permits synthesis;
/// bit 1 supplies an explicit selected-feature override, bit 2 enables it.
/// runMode: 0=resolve the complete run, 1=native, 2=synthetic, 3=unmodified.
JALIUM_API JaliumResult jalium_text_format_set_font_position(JaliumTextFormat* format,
    uint32_t variant, uint32_t flags, uint32_t runMode);

/// Intersects the face's actual character map with the supplied ranges. Disabling
/// restores its original coverage. Enabled with zero ranges excludes every character.
JALIUM_API JaliumResult jalium_text_format_set_unicode_ranges(JaliumTextFormat* format,
    const JaliumUnicodeRange* ranges, uint32_t count, int32_t enabled);
/// Queries direct face coverage, excluding system/cascade substitutes.
JALIUM_API JaliumResult jalium_text_format_get_character_coverage(JaliumTextFormat* format,
    const uint32_t* characters, uint32_t count, uint8_t* supported);
/// Copies ordered font-display states without changing layout metrics. An earlier
/// ready face preserves its glyphs; earlier pending faces claim their own ranges.
/// Input formats/arrays may be released after this call. Zero entries clear the mask.
JALIUM_API JaliumResult jalium_text_format_set_font_display(JaliumTextFormat* format,
    const JaliumFontDisplayEntry* entries, uint32_t count);

/// Registers a process-private, already-decoded sfnt font family. Data is copied.
JALIUM_API JaliumFontResource* jalium_font_resource_register(const wchar_t* family, const uint8_t* data, uint32_t size);
JALIUM_API JaliumFontResource* jalium_font_resource_acquire(const wchar_t* family);
JALIUM_API void jalium_font_resource_release(JaliumFontResource* resource);
/// Borrowed IDWriteFontCollection pointer on Windows; null on other platforms.
JALIUM_API void* jalium_font_resource_get_collection(JaliumFontResource* resource);

/// Checks an installed Apple family/face or a live process-private resource.
/// Returns 1 available, 0 missing/invalid, -1 when the platform does not support this query.
JALIUM_API int32_t jalium_font_family_is_available(const wchar_t* family);
/// Snapshots Apple system families on the calling thread; other platforms return 0.
JALIUM_API int32_t jalium_font_get_system_family_count(void);
/// Copies from the calling thread's last snapshot as nul-terminated UTF-8.
/// Null buffer with zero capacity queries bytes required. Invalid or short buffers return 0.
JALIUM_API int32_t jalium_font_copy_system_family(int32_t index, char* buffer, int32_t capacity);

/// Sets the text alignment.
/// @param format The text format.
/// @param alignment The alignment (0 = leading, 1 = trailing, 2 = center, 3 = justified).
JALIUM_API void jalium_text_format_set_alignment(JaliumTextFormat* format, int32_t alignment);

/// Sets the paragraph alignment.
/// @param format The text format.
/// @param alignment The alignment (0 = near/top, 1 = far/bottom, 2 = center).
JALIUM_API void jalium_text_format_set_paragraph_alignment(JaliumTextFormat* format, int32_t alignment);

/// Sets the text trimming mode.
/// @param format The text format.
/// @param trimming The trimming mode (0 = none, 1 = character ellipsis, 2 = word ellipsis).
JALIUM_API void jalium_text_format_set_trimming(JaliumTextFormat* format, int32_t trimming);

/// Sets word wrapping mode.
/// @param wrapping 0=wrap, 1=no_wrap, 2=character, 3=emergency_break
JALIUM_API void jalium_text_format_set_word_wrapping(JaliumTextFormat* format, int32_t wrapping);

/// Sets line spacing.
/// @param method 0=default, 1=uniform, 2=proportional
JALIUM_API void jalium_text_format_set_line_spacing(JaliumTextFormat* format, int32_t method, float spacing, float baseline);

/// Sets maximum number of lines (0 = unlimited).
JALIUM_API void jalium_text_format_set_max_lines(JaliumTextFormat* format, uint32_t maxLines);

/// Sets the per-format text rendering (anti-alias) mode.
/// Mirrors managed Jalium.UI.Media.TextRenderingMode:
///   0 = Auto      — delegate to jalium_text_set_global_antialias_mode
///   1 = Aliased   — bilevel, no antialiasing
///   2 = Grayscale — per-pixel coverage AA
///   3 = ClearType — sub-pixel AA (LCD-stripe aware)
/// Auto is the WPF default; an element that wants its own override (e.g. an
/// authoring-tool canvas that rejects sub-pixel fringe) sets Grayscale/Aliased
/// here and it wins over the process-wide setting for that one DrawText call.
JALIUM_API void jalium_text_format_set_text_rendering_mode(JaliumTextFormat* format, int32_t mode);

/// Sets the per-format text formatting mode.
/// Mirrors managed Jalium.UI.Media.TextFormattingMode:
///   0 = Ideal   — resolution-independent glyph metrics (WPF default)
///   1 = Display — pixel-snapped metrics (sharp at small sizes; less uniform
///                 across DPI scaling). Backends typically forward this to
///                 their layout engine (DWrite "GDI Classic"/"Natural", etc).
JALIUM_API void jalium_text_format_set_text_formatting_mode(JaliumTextFormat* format, int32_t mode);

/// Sets the per-format text hinting mode.
/// Mirrors managed Jalium.UI.Media.TextHintingMode:
///   0 = Auto     — backend decides
///   1 = Fixed    — full hinting (sharper static text)
///   2 = Animated — hinting suppressed (smoother subpixel animation)
/// Animated is the mode WPF storyboards switch to during a glyph's slide /
/// fade so the hinting doesn't pop a pixel mid-animation.
JALIUM_API void jalium_text_format_set_text_hinting_mode(JaliumTextFormat* format, int32_t mode);

/// Sets per-format sub-pixel glyph positioning (0 = off, default; non-zero = on).
///
/// Off: every glyph pen is snapped to a whole physical pixel (WPF Display-mode
/// stability — a character is byte-identical wherever it lands). The cost is
/// that any sub-pixel motion of the run steps by whole pixels, and under a
/// live scale each glyph crosses its own pixel boundary at a different
/// instant (the "characters tremble left/right while the box zooms" artifact).
///
/// On: the pen keeps 1/8-pixel phases measured from the FINAL screen position
/// (run origin included), and the matching phase bitmap is sampled, so glyph
/// spacing stays exact while a run slides or scales. Glyph bitmaps remain
/// crisp (point-sampled); only their placement gains sub-pixel accuracy.
/// Managed DrawText switches this on for every Ideal-formatting-mode run (the
/// default — natural fractional advances need fractional placement, or the
/// independent per-glyph rounding turns "Desktop" into "Desk to p" in bold UI
/// labels) and for text rendered under a live scale transform; Display-mode
/// text keeps the snapped path.
JALIUM_API void jalium_text_format_set_subpixel_positioning(JaliumTextFormat* format, int32_t enabled);

/// Hit-tests a point against a text layout.
JALIUM_API JaliumResult jalium_text_format_hit_test_point(
    JaliumTextFormat* format,
    const wchar_t* text, uint32_t textLength,
    float maxWidth, float maxHeight,
    float pointX, float pointY,
    JaliumTextHitTestResult* result
);

/// Gets caret position for a given text index.
JALIUM_API JaliumResult jalium_text_format_hit_test_text_position(
    JaliumTextFormat* format,
    const wchar_t* text, uint32_t textLength,
    float maxWidth, float maxHeight,
    uint32_t textPosition, int32_t isTrailingHit,
    JaliumTextHitTestResult* result
);

/// Returns the first visual line fragment of a UTF-16 range, with whole grapheme
/// boundaries. Unsupported backends return JALIUM_ERROR_NOT_SUPPORTED.
JALIUM_API JaliumResult jalium_text_format_hit_test_text_range(
    JaliumTextFormat* format,
    const wchar_t* text, uint32_t textLength,
    float maxWidth, float maxHeight,
    uint32_t textPosition, uint32_t length,
    JaliumTextRangeMetrics* result
);

/// Returns the shaped visual row containing a UTF-16 insertion position.
/// At a shared soft-wrap offset, backward affinity chooses the previous row.
/// Unsupported backends return JALIUM_ERROR_NOT_SUPPORTED.
JALIUM_API JaliumResult jalium_text_format_get_line_metrics(
    JaliumTextFormat* format,
    const wchar_t* text, uint32_t textLength,
    float maxWidth, float maxHeight,
    uint32_t textPosition, int32_t backwardAffinity,
    JaliumTextLineMetrics* result
);

/// Creates an immutable, styled, word-wrapped paragraph. This additive API
/// accepts UTF-16 explicitly on every platform and retains all font resources.
/// Spans must cover the complete input in logical order without gaps/overlaps.
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount, float maxWidth,
    float minLineHeight, int32_t alignment, int32_t direction);
/// Creates a paragraph with explicit wrapping: 0 word, 1 no wrap, 2 character.
/// This additive entry point leaves the legacy creation API and provider ABI intact.
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create_with_wrapping(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount, float maxWidth,
    float minLineHeight, int32_t alignment, int32_t direction, int32_t wrapping);
/// Shapes vertical glyph forms and mixed orientation in logical coordinates.
/// maxInlineSize wraps columns; line x/width are inline coordinates and y/height
/// are block coordinates. The caller maps columns to its physical writing mode.
/// Unsupported backends return null, without changing shared text formats.
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create_vertical(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount, float maxInlineSize,
    float minColumnWidth, int32_t alignment, int32_t direction, int32_t wrapping);
/// Vertical glyph forms with construction-time spacing and source-slice paint.
/// Units use the same logical coordinates and flags as create_advanced.
/// contextPaint is 0 or 1. Unsupported providers return null.
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create_vertical_advanced(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount,
    const JaliumTextAdvanceUnit* units, uint32_t unitCount,
    float maxInlineSize, float minColumnWidth, int32_t direction, int32_t contextPaint);
/// Upright vertical paragraph: horizontal-script character units are isolated
/// and upright; native vertical scripts retain their intrinsic orientation.
/// Used direction is LTR. Input/source positions and computed styles are unchanged.
/// Geometry remains logical inline/block. Old providers return null.
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create_upright(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount, float maxInlineSize,
    float minColumnWidth, int32_t alignment, int32_t direction, int32_t wrapping);
/// Same upright composition with construction-time advances and source-slice paint.
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create_upright_advanced(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount,
    const JaliumTextAdvanceUnit* units, uint32_t unitCount,
    float maxInlineSize, float minColumnWidth, int32_t direction, int32_t contextPaint);
/// One horizontal-in-vertical composition. Ordered, disjoint ranges address
/// original UTF-16 and contain complete character units. em is the parent's
/// computed font size; direction is -1 auto, 0 LTR or 1 RTL.
typedef struct JaliumTextCombineUnit {
    uint32_t textPosition;
    uint32_t length;
    float em;
    int32_t direction;
} JaliumTextCombineUnit;
/// Optional capability; old providers return null. orientation: 0 mixed
/// vertical, 1 upright vertical, 2 sideways glyphs in a vertical writing mode.
/// Advances, when present, cover the source without splitting a composition.
/// wrapping: 0 word, 1 no wrap, 2 character. Geometry remains logical.
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create_combined(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount,
    const JaliumTextCombineUnit* combined, uint32_t combinedCount,
    const JaliumTextAdvanceUnit* advances, uint32_t advanceCount,
    float maxInlineSize, float minColumnWidth, int32_t alignment,
    int32_t direction, int32_t wrapping, int32_t orientation, int32_t contextPaint);
/// Creates an immutable, left-aligned paragraph without automatic wrapping.
/// Hard breaks and U+2028 remain separate rows, each with independent edge
/// spacing after bidi ordering. Font shaping and glyph clusters are retained. Unsupported
/// providers return null. This does not modify any existing paragraph/provider ABI.
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create_spaced(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount,
    const JaliumTextSpacingUnit* units, uint32_t unitCount,
    float maxWidth, float minLineHeight, int32_t direction);
/// As above, with foreground paint supplied by draw_paragraph_slice. Span
/// colors do not partition shaping; callers use a common neutral span paint.
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create_context_spaced(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount,
    const JaliumTextSpacingUnit* units, uint32_t unitCount,
    float maxWidth, float minLineHeight, int32_t direction);
/// As the spaced factories above, with independent logical unit advances.
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create_advanced(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount,
    const JaliumTextAdvanceUnit* units, uint32_t unitCount,
    float maxWidth, float minLineHeight, int32_t direction);
JALIUM_API JaliumTextParagraph* jalium_text_paragraph_create_context_advanced(
    JaliumTextFormat* defaultFormat, const uint16_t* text, uint32_t textLength,
    const JaliumTextSpan* spans, uint32_t spanCount,
    const JaliumTextAdvanceUnit* units, uint32_t unitCount,
    float maxWidth, float minLineHeight, int32_t direction);
JALIUM_API void jalium_text_paragraph_destroy(JaliumTextParagraph* paragraph);
JALIUM_API uint32_t jalium_text_paragraph_line_count(JaliumTextParagraph* paragraph);
JALIUM_API JaliumResult jalium_text_paragraph_get_line(JaliumTextParagraph* paragraph,
    uint32_t line, JaliumParagraphLineMetrics* result);
/// A null results pointer with zero capacity queries the required count.
JALIUM_API JaliumResult jalium_text_paragraph_get_fragments(JaliumTextParagraph* paragraph,
    uint32_t line, JaliumTextFragmentMetrics* results, uint32_t capacity, uint32_t* count);
JALIUM_API JaliumResult jalium_text_paragraph_get_caret(JaliumTextParagraph* paragraph,
    uint32_t line, uint32_t position, int32_t backwardAffinity, JaliumParagraphCaret* result);
JALIUM_API JaliumResult jalium_text_paragraph_hit_test(JaliumTextParagraph* paragraph,
    uint32_t line, float x, JaliumParagraphCaret* result);
JALIUM_API JaliumResult jalium_text_paragraph_get_selection(JaliumTextParagraph* paragraph,
    uint32_t line, uint32_t start, uint32_t length, JaliumTextRangeMetrics* results,
    uint32_t capacity, uint32_t* count);
/// Copy the resolved caps operation at each original UTF-16 source unit.
/// length must equal the paragraph's original source length. Old backends
/// return NOT_SUPPORTED without changing the output buffer.
JALIUM_API JaliumResult jalium_text_paragraph_get_caps_operations(JaliumTextParagraph* paragraph,
    uint8_t* operations, uint32_t length);

/// Copy position modes (0=normal, 1=native, 2=synthetic, 3=unmodified) at each
/// original source unit. Exact source length required; old backends return
/// NOT_SUPPORTED without changing the destination.
JALIUM_API JaliumResult jalium_text_paragraph_get_position_modes(JaliumTextParagraph* paragraph,
    uint8_t* modes, uint32_t length);

/// Ink bounds of glyphs whose complete source cluster ends in this slice.
/// Coordinates include the line origin and baseline; an empty slice has no ink.
JALIUM_API JaliumResult jalium_text_paragraph_get_source_bounds(JaliumTextParagraph* paragraph,
    uint32_t line, uint32_t start, uint32_t length, JaliumTextRangeMetrics* result);
/// Navigate words using the immutable paragraphs' actual shaped line/caret geometry.
/// Offsets locate each paragraph in the UTF-16 document. Gaps must be paragraph breaks.
/// Direction: 0=logical forward, 1=logical backward, 2=physical right, 3=physical left.
/// Empty selection uses position and affinity; a nonempty selection is ordered.
/// The result contains the document insertion position and affinity; x is unused.
JALIUM_API JaliumResult jalium_text_paragraph_navigate_word(
    JaliumTextParagraph* const* paragraphs, const uint32_t* offsets, uint32_t count,
    const uint16_t* text, uint32_t length, uint32_t position,
    uint32_t selectionStart, uint32_t selectionLength, int32_t direction,
    int32_t backwardAffinity, JaliumParagraphCaret* result);
JALIUM_API JaliumResult jalium_render_target_draw_paragraph_line(JaliumRenderTarget* target,
    JaliumTextParagraph* paragraph, uint32_t line, float x, float y, float opacity);
/// Draw each retained glyph only when its source cluster ends in this slice.
/// Existing shaped visibility ranges also apply, independently of ownership.
JALIUM_API JaliumResult jalium_render_target_draw_paragraph_slice(JaliumRenderTarget* target,
    JaliumTextParagraph* paragraph, uint32_t line, float x, float y,
    uint32_t start, uint32_t length, float r, float g, float b, float a);
/// Same glyph ownership and visibility as draw_paragraph_slice, with brush paint.
/// Brush coordinates are in the target's current local coordinate space.
JALIUM_API JaliumResult jalium_render_target_draw_paragraph_brush(JaliumRenderTarget* target,
    JaliumTextParagraph* paragraph, uint32_t line, float x, float y,
    uint32_t start, uint32_t length, JaliumBrush* brush);

/// Measures text and returns metrics.
/// Uses DirectWrite's IDWriteTextLayout for accurate measurement.
/// @param format The text format.
/// @param text The text to measure.
/// @param textLength The length of the text (number of characters).
/// @param maxWidth The maximum width constraint (use a large value for no constraint).
/// @param maxHeight The maximum height constraint (use a large value for no constraint).
/// @param metrics Output structure to receive the text metrics.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_text_format_measure_text(
    JaliumTextFormat* format,
    const wchar_t* text,
    uint32_t textLength,
    float maxWidth,
    float maxHeight,
    JaliumTextMetrics* metrics
);

/// Gets font metrics for a text format.
/// Returns the font's ascent, descent, and line gap without needing text.
/// @param format The text format.
/// @param metrics Output structure to receive the metrics.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_text_format_get_font_metrics(
    JaliumTextFormat* format,
    JaliumTextMetrics* metrics
);

/// Gets the font and single-glyph rulers used by CSS font-relative units.
/// Set metrics->structSize to sizeof(JaliumFontUnitMetrics) before calling.
JALIUM_API JaliumResult jalium_text_format_get_font_unit_metrics(
    JaliumTextFormat* format, JaliumFontUnitMetrics* metrics);

/// Gets the selected font's MATH script scaling constants, if present.
/// Set constants->structSize to sizeof(JaliumFontMathConstants) before calling.
JALIUM_API JaliumResult jalium_text_format_get_font_math_constants(
    JaliumTextFormat* format, JaliumFontMathConstants* constants);

// ============================================================================
// Bitmap Management
// ============================================================================
//
// ALPHA CONTRACT — the raw-pixel entry points below
// (jalium_bitmap_create_from_pixels / jalium_bitmap_update_pixels) always take
// STRAIGHT (non-premultiplied) BGRA8. Callers never premultiply and never need
// to know which backend is active. Each backend converts internally to whatever
// its bitmap blend requires:
//   • D3D12 blends premultiplied (SrcBlend=ONE) → it premultiplies the pixels on
//     upload (see D3D12Backend::CreateBitmapFromPixels / D3D12Bitmap::
//     UpdatePackedPixels). The encoded path decodes to WIC 32bppPBGRA, which is
//     already premultiplied, so it is left untouched.
//   • Vulkan premultiplies while packing its replay staging buffer.
//   • The software rasterizer blends straight and uses the pixels verbatim.
// This keeps the alpha semantics uniform across backends and off the caller.

/// Creates a bitmap from encoded image data (PNG, JPEG, etc.).
/// @param ctx The rendering context.
/// @param data The encoded image data.
/// @param dataSize The size of the data in bytes.
/// @return A handle to the created bitmap, or nullptr on failure.
JALIUM_API JaliumImage* jalium_bitmap_create_from_memory(
    JaliumContext* ctx,
    const uint8_t* data,
    uint32_t dataSize
);

/// Creates a bitmap from raw BGRA8 pixel data.
/// Pixels are STRAIGHT (non-premultiplied) alpha; the backend premultiplies
/// internally if its blend needs it (see the ALPHA CONTRACT note above).
/// @param ctx The rendering context.
/// @param pixels Raw straight-alpha BGRA8 pixel buffer.
/// @param width The bitmap width in pixels.
/// @param height The bitmap height in pixels.
/// @param stride The number of bytes between two adjacent rows.
/// @return A handle to the created bitmap, or nullptr on failure.
JALIUM_API JaliumImage* jalium_bitmap_create_from_pixels(
    JaliumContext* ctx,
    const uint8_t* pixels,
    uint32_t width,
    uint32_t height,
    uint32_t stride
);

/// Gets the width of a bitmap.
/// @param bitmap The bitmap.
/// @return The width in pixels.
JALIUM_API uint32_t jalium_bitmap_get_width(JaliumImage* bitmap);

/// Gets the height of a bitmap.
/// @param bitmap The bitmap.
/// @return The height in pixels.
JALIUM_API uint32_t jalium_bitmap_get_height(JaliumImage* bitmap);

/// Updates an existing bitmap's pixels in place. Avoids the per-frame
/// CreateCommittedResource / VkImage churn that destroys swap-chain stability
/// when a video / WriteableBitmap streams BGRA8 frames at 30+fps.
/// Pixels are STRAIGHT (non-premultiplied) alpha; the backend premultiplies
/// internally if its blend needs it (see the ALPHA CONTRACT note above).
/// @param bitmap The bitmap to update. Must have the same dimensions as the new pixels.
/// @param pixels The new straight-alpha BGRA8 pixel buffer.
/// @param width Must match the bitmap's current width; otherwise the call fails.
/// @param height Must match the bitmap's current height.
/// @param stride Source row stride in bytes (must be >= width * 4).
/// @return Non-zero on success, zero on failure (size mismatch or backend doesn't support update).
JALIUM_API int32_t jalium_bitmap_update_pixels(
    JaliumImage* bitmap,
    const uint8_t* pixels,
    uint32_t width,
    uint32_t height,
    uint32_t stride
);

/// Destroys a bitmap.
/// @param bitmap The bitmap to destroy.
JALIUM_API void jalium_bitmap_destroy(JaliumImage* bitmap);

/// Draws a bitmap.
/// @param rt The render target.
/// @param bitmap The bitmap to draw.
/// @param x The destination x coordinate.
/// @param y The destination y coordinate.
/// @param width The destination width.
/// @param height The destination height.
/// @param opacity The opacity (0.0 - 1.0).
JALIUM_API void jalium_draw_bitmap(
    JaliumRenderTarget* rt,
    JaliumImage* bitmap,
    float x, float y, float width, float height,
    float opacity
);

/// Bitmap scaling-mode ordinals — must match Jalium.UI.Media.BitmapScalingMode.
/// Used by jalium_draw_bitmap_ex to pick the GPU sampler / CPU resampler kernel.
typedef enum {
    JALIUM_BITMAP_SCALING_UNSPECIFIED     = 0,  ///< Backend default — currently HighQuality.
    JALIUM_BITMAP_SCALING_LOW_QUALITY     = 1,  ///< Bilinear (no mipmap).
    JALIUM_BITMAP_SCALING_HIGH_QUALITY    = 2,  ///< Anisotropic + trilinear mipmap.
    JALIUM_BITMAP_SCALING_NEAREST_NEIGHBOR = 3, ///< Point sampling — pixel art / 1:1 UI.
    JALIUM_BITMAP_SCALING_LINEAR          = 4,  ///< Bilinear (no mipmap), explicit.
    JALIUM_BITMAP_SCALING_FANT            = 5,  ///< Treated as HighQuality (Anisotropic + mipmap).
    JALIUM_BITMAP_SCALING_PIXELATED       = 6   ///< Integer nearest stage, then smooth scaling.
} JaliumBitmapScalingMode;

/// Draws a bitmap with an explicit scaling mode.
/// @param rt The render target.
/// @param bitmap The bitmap to draw.
/// @param x The destination x coordinate.
/// @param y The destination y coordinate.
/// @param width The destination width.
/// @param height The destination height.
/// @param opacity The opacity (0.0 - 1.0).
/// @param scalingMode One of JaliumBitmapScalingMode — selects the sampler / kernel.
JALIUM_API void jalium_draw_bitmap_ex(
    JaliumRenderTarget* rt,
    JaliumImage* bitmap,
    float x, float y, float width, float height,
    float opacity,
    int scalingMode
);

// ============================================================================
// Backend Registration
// ============================================================================

/// Registers a rendering backend.
/// @param backend The backend type.
/// @param factory The factory function to create the backend.
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_register_backend(JaliumBackend backend, JaliumBackendFactory factory);

/// Registers a rendering backend with an optional availability probe.
/// @param backend The backend type.
/// @param factory The factory function to create the backend.
/// @param availability Optional callback that returns 1 when the backend can run
/// on the current machine. Null means "registered implies available".
/// @return JALIUM_OK on success.
JALIUM_API JaliumResult jalium_register_backend_ex(
    JaliumBackend backend,
    JaliumBackendFactory factory,
    JaliumBackendAvailabilityCallback availability);

/// Checks if a backend is available.
/// @param backend The backend type.
/// @return 1 if available, 0 if not.
JALIUM_API int32_t jalium_is_backend_available(JaliumBackend backend);

// ============================================================================
// Desktop Backdrop
// ============================================================================

/// Captures the desktop area at the specified screen coordinates.
/// Uses BitBlt from the screen DC to capture what's visible on screen.
/// The captured content is cached internally for use by jalium_draw_desktop_backdrop.
/// @param rt The render target.
/// @param screenX Screen X coordinate.
/// @param screenY Screen Y coordinate.
/// @param width Width to capture.
/// @param height Height to capture.
JALIUM_API void jalium_capture_desktop_area(
    JaliumRenderTarget* rt,
    int32_t screenX, int32_t screenY,
    int32_t width, int32_t height
);

/// Draws the cached desktop capture with Gaussian blur and tint overlay.
/// Must call jalium_capture_desktop_area first to populate the cached capture.
/// @param rt The render target.
/// @param x Destination X in render target coordinates.
/// @param y Destination Y in render target coordinates.
/// @param w Destination width.
/// @param h Destination height.
/// @param blurRadius Blur radius in pixels.
/// @param tintR Tint color red component (0-1).
/// @param tintG Tint color green component (0-1).
/// @param tintB Tint color blue component (0-1).
/// @param tintOpacity Tint overlay opacity (0-1).
/// @param noiseIntensity Noise overlay intensity (0-1).
/// @param saturation Saturation adjustment (1.0 = no change).
JALIUM_API void jalium_draw_desktop_backdrop(
    JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float blurRadius,
    float tintR, float tintG, float tintB, float tintOpacity,
    float noiseIntensity, float saturation
);

// ============================================================================
// In-App Backdrop Material
// ============================================================================

/// Draws an in-app backdrop filter (blur + tint) sampling the content already
/// rendered behind the rect. Legacy entry point kept for ABI compatibility;
/// prefer jalium_draw_backdrop_material.
/// @param backdropFilter CSS-style filter string (informational only).
/// @param material Material preset name (informational only).
/// @param materialTint Tint colour as "#RRGGBB"; empty = white.
JALIUM_API void jalium_draw_backdrop_filter(
    JaliumRenderTarget* rt,
    float x, float y, float width, float height,
    const char* backdropFilter,
    const char* material,
    const char* materialTint,
    float tintOpacity,
    float blurRadius,
    float cornerRadiusTL, float cornerRadiusTR,
    float cornerRadiusBR, float cornerRadiusBL
);

/// jalium_draw_backdrop_filter plus noise / saturation / luminosity.
/// Legacy entry point kept for ABI compatibility; prefer
/// jalium_draw_backdrop_material.
JALIUM_API void jalium_draw_backdrop_filter_ex(
    JaliumRenderTarget* rt,
    float x, float y, float width, float height,
    const char* backdropFilter,
    const char* material,
    const char* materialTint,
    float tintOpacity,
    float blurRadius,
    float noiseIntensity,
    float saturation,
    float luminosity,
    float cornerRadiusTL, float cornerRadiusTR,
    float cornerRadiusBR, float cornerRadiusBL
);

/// Draws an in-app backdrop material with the full parameter set
/// (JaliumBackdropMaterialDesc: blur kernel, colour pipeline, tint with alpha,
/// grain, opacity, per-corner rounding). Backends that have not implemented
/// the material path fall back to the blur + tint + noise/saturation/luminosity
/// subset, so this is safe to call on any backend.
/// @param rt The render target.
/// @param desc Material description; desc->structSize must be set.
JALIUM_API void jalium_draw_backdrop_material(
    JaliumRenderTarget* rt,
    const JaliumBackdropMaterialDesc* desc
);

// ============================================================================
// Content Transition Shader
// ============================================================================

/// Begins capturing content into an offscreen bitmap for transition shader effects.
/// @param rt The render target.
/// @param slot 0 = old content, 1 = new content.
/// @param x X position of the transition area (in DIPs).
/// @param y Y position of the transition area (in DIPs).
/// @param w Width of the transition area (in DIPs).
/// @param h Height of the transition area (in DIPs).
JALIUM_API void jalium_transition_begin_capture(JaliumRenderTarget* rt, int32_t slot,
    float x, float y, float w, float h);

/// Ends capturing content for a transition slot and restores the main render target.
/// @param rt The render target.
/// @param slot 0 = old content, 1 = new content.
JALIUM_API void jalium_transition_end_capture(JaliumRenderTarget* rt, int32_t slot);

/// Draws the transition shader effect blending old and new content bitmaps.
/// @param rt The render target.
/// @param x X position of the transition area (in DIPs).
/// @param y Y position of the transition area (in DIPs).
/// @param w Width of the transition area (in DIPs).
/// @param h Height of the transition area (in DIPs).
/// @param progress Transition progress (0.0 - 1.0).
/// @param mode Shader mode index (0-9).
/// @param cornerRadius Uniform corner radius (in DIPs) clipping the transition area (0 = square).
JALIUM_API void jalium_draw_transition_shader(JaliumRenderTarget* rt,
    float x, float y, float w, float h, float progress, int32_t mode, float cornerRadius);

/// Draws a previously captured transition bitmap to the current render target.
/// @param rt Render target handle.
/// @param slot Transition slot to draw from (0 or 1).
/// @param x Destination X position (in DIPs).
/// @param y Destination Y position (in DIPs).
/// @param w Destination width (in DIPs).
/// @param h Destination height (in DIPs).
/// @param opacity Opacity to apply (0.0 - 1.0).
JALIUM_API void jalium_draw_captured_transition(JaliumRenderTarget* rt,
    int32_t slot, float x, float y, float w, float h, float opacity);

// ============================================================================
// Liquid Glass Effect
// ============================================================================

/// Draws a liquid glass effect with SDF-based refraction, highlight, and inner shadow.
/// Captures current render target content, applies Gaussian blur, then renders
/// the full liquid glass pipeline (refraction + chromatic aberration + edge highlight
/// + inner shadow + composite) in a single pass.
/// @param rt The render target.
/// @param x X position of the glass panel.
/// @param y Y position of the glass panel.
/// @param w Width of the glass panel.
/// @param h Height of the glass panel.
/// @param cornerRadius Border radius in pixels.
/// @param blurRadius Gaussian blur radius in pixels (default 8).
/// @param refractionAmount UV displacement strength in pixels (default 60).
/// @param chromaticAberration Color dispersion 0-1 (0=off, 1=full).
/// @param tintR Tint color red component (0-1).
/// @param tintG Tint color green component (0-1).
/// @param tintB Tint color blue component (0-1).
/// @param tintOpacity Tint overlay opacity (0-1).
// ============================================================================
// Element Effect Capture & Rendering
// ============================================================================

/// Begins capturing element content into an offscreen bitmap for effect processing.
/// All subsequent drawing calls will be redirected to the offscreen bitmap.
/// @param rt The render target.
/// @param x X position of the capture area (in DIPs).
/// @param y Y position of the capture area (in DIPs).
/// @param w Width of the capture area (in DIPs).
/// @param h Height of the capture area (in DIPs).
JALIUM_API void jalium_effect_begin_capture(JaliumRenderTarget* rt,
    float x, float y, float w, float h);

/// Ends capturing element content and restores the main render target.
/// @param rt The render target.
JALIUM_API void jalium_effect_end_capture(JaliumRenderTarget* rt);

/// Applies a Gaussian blur effect to the captured element content and draws it.
/// Must be called after jalium_effect_begin_capture / jalium_effect_end_capture.
/// @param rt The render target.
/// @param x X position to draw at (in DIPs).
/// @param y Y position to draw at (in DIPs).
/// @param w Width of the draw area (in DIPs).
/// @param h Height of the draw area (in DIPs).
/// @param radius Blur radius (in DIPs).
JALIUM_API void jalium_draw_blur_effect(JaliumRenderTarget* rt,
    float x, float y, float w, float h, float radius,
    float uvOffsetX, float uvOffsetY);

/// Applies an element blur with the selected kernel (0 Gaussian, 1 Box).
/// Backends without the optional kernel provider report NOT_SUPPORTED.
JALIUM_API JaliumResult jalium_draw_blur_effect_kernel(JaliumRenderTarget* rt,
    float x, float y, float w, float h, float radius, int32_t kernelType,
    float uvOffsetX, float uvOffsetY);

/// Applies a drop shadow effect to the captured element content and draws it.
/// Draws the shadow (offset + blurred alpha) behind the original content.
/// Must be called after jalium_effect_begin_capture / jalium_effect_end_capture.
/// @param rt The render target.
/// @param x X position to draw at (in DIPs).
/// @param y Y position to draw at (in DIPs).
/// @param w Width of the draw area (in DIPs).
/// @param h Height of the draw area (in DIPs).
/// @param blurRadius Shadow blur radius (in DIPs).
/// @param offsetX Shadow X offset (in DIPs).
/// @param offsetY Shadow Y offset (in DIPs).
/// @param r Shadow color red (0-1).
/// @param g Shadow color green (0-1).
/// @param b Shadow color blue (0-1).
/// @param a Shadow opacity (0-1).
JALIUM_API void jalium_draw_drop_shadow_effect(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float blurRadius, float offsetX, float offsetY,
    float r, float g, float b, float a,
    float uvOffsetX, float uvOffsetY,
    float cornerTL, float cornerTR, float cornerBR, float cornerBL);

/// Draws a drop shadow with independent horizontal/vertical radii at each corner.
/// This is an optional side interface and does not alter the RenderTarget vtable.
JALIUM_API JaliumResult jalium_draw_drop_shadow_effect_elliptical(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float blurRadius, float offsetX, float offsetY,
    float r, float g, float b, float a,
    float uvOffsetX, float uvOffsetY,
    const JaliumEllipticalRectClip* contour);

/// Draws an outer shadow with a perimeter already expanded or contracted by spread.
/// The original x/y/w/h are retained for compositing the captured content above it.
/// Older backends return NOT_SUPPORTED through the optional side interface.
JALIUM_API JaliumResult jalium_draw_drop_shadow_effect_spread_elliptical(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float blurRadius, float offsetX, float offsetY,
    float r, float g, float b, float a,
    float uvOffsetX, float uvOffsetY,
    const JaliumEllipticalRectClip* spreadContour);

/// Draws a CSS outer box-shadow, excluding the original border-box interior.
JALIUM_API JaliumResult jalium_draw_css_box_shadow_effect_elliptical(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float blurRadius, float offsetX, float offsetY,
    float r, float g, float b, float a,
    float uvOffsetX, float uvOffsetY,
    const JaliumEllipticalRectClip* originalContour,
    const JaliumEllipticalRectClip* spreadContour);

JALIUM_API JaliumResult jalium_paint_css_outer_shadow_layer_elliptical(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float blurRadius, float offsetX, float offsetY,
    float r, float g, float b, float a,
    const JaliumEllipticalRectClip* originalContour,
    const JaliumEllipticalRectClip* spreadContour);

JALIUM_API JaliumResult jalium_paint_css_inner_shadow_layer_elliptical(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float blurRadius, float offsetX, float offsetY, float spreadRadius,
    float r, float g, float b, float a,
    const JaliumEllipticalRectClip* contour);

/// Returns 1 when the render target implements both direct CSS shadow layers.
JALIUM_API int32_t jalium_supports_css_shadow_layers(JaliumRenderTarget* rt);

/// Applies CSS filter drop-shadow() to the captured input alpha mask.
/// captureX/Y/W/H identify the padded isolated capture; x/y/w/h remain the
/// original content rectangle. Older backends return NOT_SUPPORTED.
JALIUM_API JaliumResult jalium_draw_filter_drop_shadow_effect(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float captureX, float captureY, float captureW, float captureH,
    float blurRadius, float offsetX, float offsetY,
    float r, float g, float b, float a);

/// Applies a CSS text-shadow list to the isolated text-and-decoration capture.
/// `layers` has `layer_count` entries of seven floats in authored order:
/// blur radius, X/Y offsets, straight RGB, and opacity.
JALIUM_API JaliumResult jalium_draw_css_text_shadows(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float captureX, float captureY, float captureW, float captureH,
    const float* layers, uint32_t layer_count);

/// Paints only the shadow layers. The caller paints the text and decoration
/// after all inline fragments' shadows, keeping adjacent text above them.
JALIUM_API JaliumResult jalium_draw_css_text_shadows_only(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float captureX, float captureY, float captureW, float captureH,
    const float* layers, uint32_t layer_count);

JALIUM_API void jalium_draw_outer_glow_effect(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float glowSize, float r, float g, float b, float a, float intensity,
    float uvOffsetX, float uvOffsetY,
    float cornerTL, float cornerTR, float cornerBR, float cornerBL);

JALIUM_API void jalium_draw_inner_shadow_effect(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float blurRadius, float offsetX, float offsetY,
    float r, float g, float b, float a,
    float uvOffsetX, float uvOffsetY,
    float cornerTL, float cornerTR, float cornerBR, float cornerBL);

JALIUM_API JaliumResult jalium_draw_inner_shadow_effect_elliptical(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float blurRadius, float offsetX, float offsetY, float spreadRadius,
    float r, float g, float b, float a,
    float uvOffsetX, float uvOffsetY,
    const JaliumEllipticalRectClip* contour);

/// Adds an inset CSS shadow layer without re-compositing captured content.
JALIUM_API JaliumResult jalium_draw_inner_shadow_layer_elliptical(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float blurRadius, float offsetX, float offsetY, float spreadRadius,
    float r, float g, float b, float a,
    float uvOffsetX, float uvOffsetY,
    const JaliumEllipticalRectClip* contour);

JALIUM_API void jalium_draw_color_matrix_effect(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    const float* matrix);

/// Whether this target supports grouped A8 masks of completed element captures.
JALIUM_API int32_t jalium_render_target_supports_alpha_masks(JaliumRenderTarget* rt);
// Optional extension. Modes 0..16 match CssBlendMode; the input is the last
// completed effect capture. The RenderTarget base vtable remains unchanged.
JALIUM_API int32_t jalium_render_target_supports_blend_modes(JaliumRenderTarget* rt);
JALIUM_API JaliumResult jalium_draw_blend_effect(JaliumRenderTarget* rt,
    uint32_t mode, float x, float y, float w, float h);

/// Begins a mask group without applying a second antialiased geometry boundary.
/// End with jalium_effect_end_capture after a successful return.
JALIUM_API JaliumResult jalium_alpha_mask_begin_capture(JaliumRenderTarget* rt,
    float x, float y, float w, float h);

/// Applies a borrowed A8 image to the last completed element capture.
/// Mask and capture rectangles use current local drawing coordinates.
JALIUM_API JaliumResult jalium_draw_alpha_mask_effect(JaliumRenderTarget* rt,
    const uint8_t* pixels,uint32_t bytes,uint32_t width,uint32_t height,uint32_t stride,
    float maskX,float maskY,float maskW,float maskH,float captureX,float captureY,float captureW,float captureH);

/// Applies an ordered CSS color-matrix filter chain to the captured content.
/// Each stage clamps before the next stage reads it. The matrix array contains
/// 20 floats per stage: four RGBA coefficient rows and one offset row.
JALIUM_API JaliumResult jalium_draw_color_matrix_chain_effect(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    const float* matrices, uint32_t matrixCount);

JALIUM_API void jalium_draw_emboss_effect(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float amount, float lightDirX, float lightDirY, float relief);

/// Applies a custom pixel shader effect to the captured element content and draws it.
/// The captured content is exposed to the shader as t0/s0, and the provided
/// float constants are uploaded to constant buffer register b0.
JALIUM_API void jalium_draw_shader_effect(JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    const uint8_t* shaderBytecode,
    uint32_t shaderBytecodeSize,
    const float* constants,
    uint32_t constantFloatCount);

/// Optional backend diagnostic for the most recent custom shader draw. Backends
/// without the extension return NOT_SUPPORTED. The draw keeps its original
/// content visible when compilation or a bytecode format is unsupported.
JALIUM_API JaliumResult jalium_render_target_get_last_shader_effect_result(JaliumRenderTarget* rt);

JALIUM_API void jalium_draw_shader_effect_hlsl(JaliumRenderTarget* rt,
    float x,float y,float w,float h,const char* source,
    const float* constants,uint32_t constantFloatCount);
JALIUM_API void jalium_draw_glowing_border_highlight(JaliumRenderTarget* rt,
    float x,float y,float w,float h,float phase,float r,float g,float b,
    float stroke,float trail,float dim,float screenW,float screenH);
JALIUM_API void jalium_draw_glowing_border_transition(JaliumRenderTarget* rt,
    float fx,float fy,float fw,float fh,float tx,float ty,float tw,float th,
    float head,float tail,float phase,float r,float g,float b,
    float stroke,float trail,float dim,float screenW,float screenH);
JALIUM_API void jalium_draw_ripple_effect(JaliumRenderTarget* rt,
    float x,float y,float w,float h,float progress,float r,float g,float b,
    float stroke,float dim,float screenW,float screenH);

// ============================================================================
// Content Border (U-shape, no top edge)
// ============================================================================

/// Draws a content border with rounded bottom corners (U-shape, no top edge).
/// The fill covers the full rectangle with bottom rounded corners.
/// The stroke draws only left + bottom + right edges (open top).
/// @param rt The render target.
/// @param x The x coordinate.
/// @param y The y coordinate.
/// @param width The width.
/// @param height The height.
/// @param blRadius Bottom-left corner radius.
/// @param brRadius Bottom-right corner radius.
/// @param fillBrush The brush for the fill (nullable).
/// @param strokeBrush The brush for the stroke (nullable).
/// @param strokeWidth The stroke width.
JALIUM_API void jalium_draw_content_border(
    JaliumRenderTarget* rt,
    float x, float y, float width, float height,
    float blRadius, float brRadius,
    JaliumBrush* fillBrush, JaliumBrush* strokeBrush,
    float strokeWidth
);

JALIUM_API void jalium_draw_liquid_glass(
    JaliumRenderTarget* rt,
    float x, float y, float w, float h,
    float cornerRadius,
    float blurRadius,
    float refractionAmount,
    float chromaticAberration,
    float tintR, float tintG, float tintB, float tintOpacity,
    float lightX, float lightY,
    float highlightBoost,
    int32_t shapeType,
    float shapeExponent,
    int32_t neighborCount,
    float fusionRadius,
    const float* neighborData
);

#ifdef __cplusplus
}
#endif
