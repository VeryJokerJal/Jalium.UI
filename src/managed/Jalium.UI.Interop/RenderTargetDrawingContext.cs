using System.Buffers;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Jalium.UI;
using Jalium.UI.Diagnostics;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.UI.Rendering;
using Jalium.UI.Styling;

namespace Jalium.UI.Interop;

/// <summary>
/// A DrawingContext implementation that renders to a RenderTarget.
/// </summary>
public sealed class RenderTargetDrawingContext : DrawingContextAdapter, IOffsetDrawingContext, IClipBoundsDrawingContext, IOpacityDrawingContext, IEffectDrawingContext, ITransformDrawingContext, ICacheableDrawingContext, ILayerCompositingDrawingContext, IAlphaMaskDrawingContext, IBlendDrawingContext
{
    private static readonly ConditionalWeakTable<PathGeometry, FrozenPathGeometryInfo>
        s_frozenPathGeometryInfo = new();
    private static readonly ConditionalWeakTable<PathFigure, FlattenedDashFigure>
        s_frozenDashFigures = new();

    private sealed class FlattenedDashFigure(double tolerance, Point[] points)
    {
        public double Tolerance { get; } = tolerance;
        public Point[] Points { get; } = points;
    }

    private sealed class FrozenPathGeometryInfo
    {
        public FrozenPathGeometryInfo(PathGeometry geometry)
        {
            Bounds = geometry.Bounds;
            FillFigures = geometry.Figures.Where(static figure => figure.IsFilled).ToArray();
        }

        public Rect Bounds { get; }
        public PathFigure[] FillFigures { get; }
    }

    private const int MaxBrushCacheSize = 256;
    private const int MaxTextFormatCacheSize = 64;
    private const int InlineDashCapacity = 32;
    // Bitmap limits belong to RenderContext so a small catalog can choose a
    // bounded hot set without reducing the defaults for larger applications.
    // Current-frame textures remain protected from cache-pressure eviction.

    private readonly RenderTarget _renderTarget;
    private readonly RenderContext _context;
    private readonly Dictionary<BrushCacheKey, NativeBrush> _brushCache = new();
    private readonly Dictionary<TextFormatCacheKey, NativeTextFormat> _textFormatCache = new();
    private readonly Dictionary<ImageSource, BitmapCacheEntry> _bitmapCache = new();
    private readonly Stack<DrawingState> _stateStack = new();

    // Sub-pixel outward nudge applied ONLY to the managed cull clip (CurrentClipBounds),
    // never to the native GPU scissor. It converts Rect.IntersectsWith's strict-edge test into
    // a real overlap so an element flush against the pixel-snapped clip boundary is still
    // admitted for redraw, guaranteeing the cull clip is a SUPERSET of the cleared pixels on a
    // partial frame. Under-admit after a clear = 1-frame flicker; over-admit = harmless
    // overdraw (still scissored by the unchanged aliased clip).
    private const double ClipCullEpsilon = 0.25;

    private readonly Stack<Rect?> _clipBoundsStack = new();
    private readonly Stack<PushedEffect> _effectStack = new();
    private readonly HashSet<IEffect> _effectApplicationPath =
        new(ReferenceEqualityComparer.Instance);

    // Depth of non-translate (scale/rotate/skew/matrix) transforms currently active
    // on the transform stack. Translate transforms go through the managed Offset
    // fast-path and do NOT increment this. When > 0, the managed coordinate space
    // (design coord + accumulated translate) no longer matches the actual screen
    // space, so any clip rect pushed before these transforms cannot be used for
    // managed culling against childBounds — native D2D clipping continues to be
    // correct because D2D applies the matrix itself.
    private int _nativeTransformDepth;

    // Full current native transform matrix mirrored on the managed side. The
    // native renderer applies transforms on the CPU (see AddText/AddSdfRect),
    // which scales bitmap-backed content (text glyph atlases, bitmaps) and
    // causes blurring under ScaleTransform. Mirroring the matrix here lets
    // DrawText pre-rasterize glyphs at screen resolution by pushing an inverse
    // transform and a scaled-up font size — giving a crisp result identical
    // to what D2D/DirectWrite would produce with matrix-aware text rendering.
    // Elements are m11, m12, m21, m22, dx, dy (same layout as Transform2D).
    private readonly double[] _currentNativeMatrix = new double[6] { 1, 0, 0, 1, 0, 0 };
    private readonly Stack<double[]> _nativeMatrixStack = new();

    // ── Retained GPU layer state (damage-driven composited-animation fast path) ──
    // Cached native capability (queried once); env kill-switch.
    private bool? _supportsRetainedLayers;
    private static readonly bool s_retainedLayersDisabled =
        Environment.GetEnvironmentVariable("JALIUM_DISABLE_RETAINED_LAYERS") == "1";

    // Kill-switch for sub-pixel glyph positioning — both the Ideal-mode identity
    // path (exact inter-glyph spacing for static text) and the scale-compensated
    // DrawText branch (no per-glyph trembling under a live zoom).
    // JALIUM_TEXT_SUBPIXEL_POSITIONING=0 restores the whole-pixel pen snapping of
    // every glyph everywhere — useful to A/B "Desk to p" spacing / zoom tremble
    // against the fix.
    private static readonly bool s_subpixelPositioningDisabled =
        Environment.GetEnvironmentVariable("JALIUM_TEXT_SUBPIXEL_POSITIONING") == "0";

    // True between BeginLayerCapture / EndLayerCapture (the RT is redirected into a
    // layer texture). Prevents nested layer capture.
    private bool _inLayerCapture;
    // Count of ambient PushOpacity scopes currently active. A subtree is only
    // layer-eligible when this is 0, so the realize does not bake an ancestor's
    // opacity into the cached texture (the composite would re-apply it).
    private int _opacityDepth;
    // While capturing a layer, ShouldRenderChild must cull against the LAYER bounds
    // (so the whole subtree is captured), not the window dirty-region clip. When
    // set, CurrentClipBounds maps it back through any live child transform.
    private Rect? _layerCaptureClipBounds;
    // Native D3D12 captures rebase screen coordinates to a texture-local origin.
    // Keep all capture kinds in one stack: a transition can contain an effect
    // scope, but native only redirects the outermost capture.
    private readonly Stack<Rect> _offscreenCaptureBounds = new();
    private readonly Stack<(int Slot, bool Opened)> _transitionCaptureScopes = new();
    private readonly bool[] _suppressedTransitionSlots = new bool[2];
    private bool _layerCaptureTransformPushed;
    // Depth of open effect captures (BeginEffectCapture..EndEffectCapture).
    // While > 0, CurrentClipBounds returns the innermost entry of
    // _effectCaptureCullOverrideStack instead of the window dirty-region /
    // ancestor-viewport clip — see the stack and the getter for why.
    private int _effectCaptureCullSuspendDepth;
    // One SURFACE-space capture rect per open BeginEffectCapture scope, mapped
    // through the same TransformRectAabb path PushClipBounds applies, so the
    // CurrentClipBounds getter can map it back into the drawing space at ANY
    // transform depth reached inside the capture. While a capture is open this
    // REPLACES the dirty-region / viewport clip as the cull source: the capture
    // texture is rebuilt from scratch every frame (no "kept from last frame"
    // pixels), so culling against the damage rect would punch holes into the
    // content the effect samples — but content outside the capture rect can
    // never reach the offscreen texture at all, so culling against the rect
    // keeps the capture complete WITHOUT re-emitting an entire long subtree
    // under an effect on every small-dirty-rect animation frame (the managed
    // emit cost was O(whole subtree) per frame while culling was suspended
    // outright). Kept in lockstep with _effectCaptureCullSuspendDepth.
    private readonly Stack<Rect> _effectCaptureCullOverrideStack = new();

    // ── Effect capture under a live non-translate transform ────────────────
    // An element effect is captured while its ancestors' RenderTransform /
    // LayoutTransform / Viewbox zoom is live on the native matrix stack, so the
    // offscreen texture holds SCREEN-space pixels (the capture applies the
    // matrix once). The composite must therefore be a 1:1 screen-space blit
    // instead of "pre-transform rect × live matrix" — otherwise the content is
    // transformed a second time on the way back and cropped to the singly-
    // transformed rect (a scaled shadow layer showed a square dark slab behind
    // its pill). One frame per open BeginEffectCapture scope, popped by
    // EndEffectCapture into _lastEndedEffectCapture for the ApplyElementEffect
    // that follows: it carries the SCREEN-space capture origin the composite's
    // UV offset must be relative to. Cleared with the cull override on the
    // per-frame self-heal.
    private readonly Stack<EffectCaptureFrame> _effectCaptureFrameStack = new();
    private EffectCaptureFrame _lastEndedEffectCapture;
    private readonly float[] _effectInverseMatrixScratch = new float[6];

    /// <summary>
    /// Screen-space (surface DIP) origin of an effect capture. <see cref="Transformed"/>
    /// is true when a non-identity native matrix was live at BeginEffectCapture, i.e.
    /// when <see cref="ScreenX"/>/<see cref="ScreenY"/> differ from the untransformed
    /// rect the caller passed.
    /// </summary>
    internal readonly record struct EffectCaptureFrame(
        double ScreenX, double ScreenY, double ScreenWidth, double ScreenHeight, bool Transformed);

    // Scoped opt-out for effects that deliberately deform their content with
    // the active matrix. Liquid glass drag uses this so text follows the same
    // transform as child borders and bitmaps instead of becoming a font-size
    // substitution inside the panel.
    private int _nativeTextTransformDepth;
    private long _bitmapCacheBytes;
    private long _bitmapCacheSequence;
    // Monotonic per-frame id, advanced once per render at the end of
    // TrimBitmapCacheIfNeeded (which every drawing context reaches via
    // TrimCacheIfNeeded). Cache entries touched in the current frame are never evicted
    // — this is what stops the per-frame upload thrash of currently-visible textures.
    // volatile for cross-thread visibility on the opt-in render-thread path (exact on
    // the default inline path where draw + trim are sequential on the UI thread).
    private volatile int _currentFrameId;
    private long _brushCacheSequence;
    private long _textFormatCacheSequence;
    private bool _closed;

    /// <summary>
    /// A relative gradient's native coordinates depend on the destination
    /// bounds. Keying only by managed brush identity made a shared gradient
    /// thrash between every differently-positioned control on every frame.
    /// Solid brushes share native resources by RGB and effective alpha. Other
    /// brushes retain reference identity and their mapping rectangle.
    /// </summary>
    private readonly struct BrushCacheKey : IEquatable<BrushCacheKey>
    {
        public BrushCacheKey(Brush brush, long boundsKey)
        {
            Brush = brush;
            BoundsKey = boundsKey;
        }

        public BrushCacheKey(Color color, float alpha)
        {
            Brush = null;
            uint rgb = ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
            BoundsKey = ((long)rgb << 32) | (uint)BitConverter.SingleToInt32Bits(alpha);
        }

        public Brush? Brush { get; }
        public long BoundsKey { get; }

        public bool Equals(BrushCacheKey other) =>
            ReferenceEquals(Brush, other.Brush) && BoundsKey == other.BoundsKey;

        public override bool Equals(object? obj) =>
            obj is BrushCacheKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(Brush is null ? 0 : RuntimeHelpers.GetHashCode(Brush), BoundsKey);
    }

    private readonly record struct TextFormatCacheKey(
        string FontFamily,
        double FontSize,
        int FontWeight,
        int FontStyle,
        int TextRenderingMode,
        int TextFormattingMode,
        int TextHintingMode,
        bool SubpixelPositioning, bool NoWrap, TextAlignment Alignment, int Direction, long FontEpoch);

    private sealed class BitmapCacheEntry
    {
        public BitmapCacheEntry(NativeBitmap bitmap, long estimatedBytes, long lastAccessSequence, long contentGeneration = 0)
        {
            Bitmap = bitmap;
            EstimatedBytes = estimatedBytes;
            LastAccessSequence = lastAccessSequence;
            ContentGeneration = contentGeneration;
        }

        public NativeBitmap Bitmap { get; }
        public long EstimatedBytes { get; }
        public long LastAccessSequence { get; set; }
        /// <summary>
        /// <see cref="ImageSource.ContentGeneration"/> of the pixels this entry actually uploaded.
        /// A mismatch on lookup means the source replaced its raster under a reference-equal
        /// identity, so the cached texture holds the wrong bytes: the entry either updates pixels
        /// in-place (D3D12 / Vulkan, <see cref="WriteableBitmap"/> only) and re-stamps this, or is
        /// dropped and re-uploaded.
        /// </summary>
        /// <remarks>
        /// This deliberately covers every source kind rather than just <see cref="WriteableBitmap"/>.
        /// The old test was <c>imageSource is WriteableBitmap &amp;&amp; revision differs</c>, which
        /// made a <see cref="BitmapImage"/> that upgraded its display bucket permanently
        /// un-detectable: the cache kept serving the small first decode, so the upgrade paid a
        /// full native decode and changed nothing on screen — no crash, no log line.
        /// </remarks>
        public long ContentGeneration { get; set; }

        /// <summary>
        /// Per-frame id at which this entry was last drawn. When it equals the current
        /// frame id the texture is in active use this frame and must never be evicted —
        /// the render thread may still be sampling it, and evicting + re-uploading
        /// visible bitmaps every frame is exactly the thrash this prevents.
        /// </summary>
        public int LastFrameUsed { get; set; }
    }

    /// <summary>
    /// Snapshot of a <see cref="DrawingContext.PushEffect(IEffect,Rect)"/> call. We store the
    /// <b>full capture region</b> (element bounds inflated by the effect's
    /// padding), not just the element bounds — that way <see cref="DrawingContext.PopEffect"/>
    /// can draw the whole blurred/shadowed/shader'd extent back onto the main
    /// target, including the padding where blur soft edges live. Drawing only
    /// the element bounds would crop those soft edges off, leaving the central
    /// pixels dominant and the original silhouette visible through the "blur".
    /// </summary>
    private readonly struct PushedEffect
    {
        public PushedEffect(IEffect effect, float x, float y, float w, float h,
            float captureX, float captureY)
        {
            Effect = effect;
            X = x; Y = y; W = w; H = h;
            CaptureX = captureX; CaptureY = captureY;
        }

        public IEffect Effect { get; }
        public float X { get; }   // capture region top-left x, on main RT
        public float Y { get; }   // capture region top-left y
        public float W { get; }   // capture region width (element + horizontal padding)
        public float H { get; }   // capture region height (element + vertical padding)
        public float CaptureX { get; }  // offscreen texture origin (same as X in this design)
        public float CaptureY { get; }
    }

    // Ellipse batch buffer for particle brush optimization
    private float[]? _ellipseBatchBuffer;
    private int _ellipseBatchCount;
    private bool _isEllipseBatching;

    // ─── SVG / Vector Drawing Performance Diagnostics ───
    private Stopwatch? _svgDiagStopwatch;
    private int _svgDrawGeometryCount;
    private int _svgDrawPathNativeCount;
    private int _svgDrawPathPolygonCount;
    private int _svgDrawCompoundCount;
    private int _svgPushTransformCount;
    private int _svgPopCount;
    private long _svgGetBrushTicks;
    private long _svgPathBuildTicks;
    private long _svgNativeCallTicks;
    private long _svgBoundsCalcTicks;
    private bool _svgDiagActive;
    private static int s_svgFrameNumber;

    // ─── SVG Rasterization Cache ───
    // Caches the rasterized BitmapImage for vector drawings to avoid
    // re-tessellating hundreds of paths every frame.
    // Uses BitmapImage (not NativeBitmap directly) so that the existing
    // GetNativeBitmap / _bitmapCache pipeline handles D3D12 resource lifecycle.
    private sealed class VectorDrawingCacheEntry
    {
        public long SourceGeneration;
        public BitmapImage? RasterizedBitmap;
        public int PixelWidth;
        public int PixelHeight;
        public Size? SvgViewportSize;
        public Drawing? SourceDrawing;

        /// <summary>
        /// The inner <see cref="ImageSource"/>s the rasterization read pixels from, each with the
        /// <see cref="ImageSource.ContentGeneration"/> that was baked into this raster.
        /// </summary>
        /// <remarks>
        /// <para>The entry is keyed on the OUTER vector source, but a <see cref="DrawingImage"/>
        /// wrapping an <see cref="ImageDrawing"/> — or a shape filled with an
        /// <see cref="ImageBrush"/> — bakes an inner bitmap's pixels into this raster. The first
        /// rasterization of a URI-backed inner source necessarily runs before its deferred decode
        /// has published anything, and produces a valid, entirely blank buffer. Without this list
        /// the publish raises <c>RasterChanged</c> for the INNER source, the eviction looks that
        /// inner source up under the outer key, misses, and the blank raster is served for the life
        /// of the window (the context outlives every frame) unless the draw rect happens to change
        /// size.</para>
        /// <para>Generations as well as identities, for the same division of labour the GPU bitmap
        /// cache uses: the compare is what guarantees CORRECTNESS on the next draw, and the event
        /// is what makes the release PROMPT. The compare is the half that still holds when no
        /// eviction is delivered at all — a host with no dispatcher pumping the decode notifier, a
        /// context whose drain has not run yet — and the event is the half that covers a publish
        /// landing DURING the rasterization, whose generation this list would otherwise record as
        /// already included.</para>
        /// </remarks>
        public List<(ImageSource Source, long Generation)>? TouchedSources;

        /// <summary>
        /// Whether every source this raster was built from still carries the pixels it was built
        /// from.
        /// </summary>
        public bool MatchesTouchedSourceGenerations()
        {
            if (TouchedSources is null)
            {
                return true;
            }

            for (var i = 0; i < TouchedSources.Count; i++)
            {
                var (source, generation) = TouchedSources[i];
                if (source.ContentGeneration != generation)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Whether this raster was built from <paramref name="source"/>'s pixels.</summary>
        public bool DependsOn(ImageSource source)
        {
            if (TouchedSources is null)
            {
                return false;
            }

            for (var i = 0; i < TouchedSources.Count; i++)
            {
                if (ReferenceEquals(TouchedSources[i].Source, source))
                {
                    return true;
                }
            }

            return false;
        }
    }
    private readonly Dictionary<ImageSource, VectorDrawingCacheEntry> _vectorDrawingCache = new();
    private readonly Dictionary<(PathGeometry Geometry, ImageBrush Brush, Pen? StrokePen), MaskedImageSource> _imageMaskSources = new();
    private long _imageMaskSequence;

    private sealed class MaskedImageSource : IDisposable
    {
        private readonly PathGeometry _original;
        private readonly PathGeometry _shape;
        private readonly GeometryDrawing _drawing;
        internal DrawingImage Image { get; }
        internal long LastUsed;

        internal MaskedImageSource(PathGeometry geometry, ImageBrush brush, Pen? strokePen)
        {
            _original = geometry;
            // Geometry.Transform is already on the native drawing stack.
            _shape = new PathGeometry { Figures = geometry.Figures, FillRule = geometry.FillRule };
            _drawing = strokePen is null
                ? new GeometryDrawing(brush, null, _shape)
                : new GeometryDrawing(null, strokePen, _shape);
            Image = new DrawingImage(_drawing);
            if (!geometry.IsFrozen) geometry.Changed += GeometryChanged;
        }

        private void GeometryChanged(object? sender, EventArgs args)
        {
            if (!ReferenceEquals(_shape.Figures, _original.Figures)) _shape.Figures = _original.Figures;
            _shape.FillRule = _original.FillRule;
        }

        public void Dispose()
        {
            _original.Changed -= GeometryChanged;
            _shape.Figures = new PathFigureCollection();
            _drawing.Brush = null;
            _drawing.Pen = null;
            Image.Drawing = null;
        }
    }

    private void DrawMaskedImageBrush(ImageBrush brush, PathGeometry geometry, Pen? strokePen = null)
    {
        if (_renderTarget.Backend == RenderBackend.Metal && strokePen == null &&
            TryDrawMetalImageBrushFill(brush, geometry)) return;
        if (brush.CssImageLayout is { } layout &&
            geometry.Bounds.Width > 0 && geometry.Bounds.Height > 0)
        {
            if (layout.Resolve(geometry.Bounds.Width, geometry.Bounds.Height) is not ImageBrush resolved) return;
            brush = resolved;
            if (strokePen is not null) strokePen.Brush = brush;
        }
        var key = (geometry, brush, strokePen);
        if (!_imageMaskSources.TryGetValue(key, out var source))
            _imageMaskSources[key] = source = new MaskedImageSource(geometry, brush, strokePen);
        source.LastUsed = ++_imageMaskSequence;
        DrawImage(source.Image, source.Image.Drawing!.Bounds);
        // Vector raster caching supplies decode dependency tracking and device
        // lifetime handling; this adapter bounds the extra geometry/brush pairs.
        while (_imageMaskSources.Count > 16 || MaskRasterBytes() > 64L * 1024 * 1024 && _imageMaskSources.Count > 1)
        {
            var oldest = _imageMaskSources.Where(pair => !ReferenceEquals(pair.Value, source)).MinBy(pair => pair.Value.LastUsed);
            if (_vectorDrawingCache.TryGetValue(oldest.Value.Image, out var raster)) DropVectorRaster(oldest.Value.Image, raster);
            _imageMaskSources.Remove(oldest.Key);
            oldest.Value.Dispose();
        }
    }

    private bool TryDrawMetalImageBrushFill(ImageBrush brush, PathGeometry geometry)
    {
        _pathCommandBuffer ??= new List<float>(256);
        var commands = _pathCommandBuffer;
        commands.Clear();
        if (_pathEdgeMode > 0) { commands.Add(8f); commands.Add(_pathEdgeMode); }
        bool hasFigure = false;
        foreach (var figure in geometry.Figures)
        {
            if (!figure.IsFilled) continue;
            hasFigure = true;
            commands.Add(2f); commands.Add((float)(figure.StartPoint.X + Offset.X)); commands.Add((float)(figure.StartPoint.Y + Offset.Y));
            AppendFigureSegments(commands, figure, figure.StartPoint, Offset.X, Offset.Y, nativeArcs: true);
            if (figure.IsClosed) commands.Add(5f);
        }
        if (!hasFigure) return true;
        if (!_renderTarget.TryPushPathClip(0, 0, CopyPathCommands(commands), commands.Count, geometry.FillRule == FillRule.Nonzero ? 1 : 0))
            return false;
        var bounds = geometry.Bounds;
        bounds = new Rect(bounds.X + Offset.X, bounds.Y + Offset.Y, bounds.Width, bounds.Height);
        try { FillImageBrushTiles(brush, bounds, ImageBrushClipKind.None, 0, 0, 0, 0, 0, 0); }
        finally { _renderTarget.PopClip(); }
        return true;
    }

    private bool TryDrawImageBrushStroke(Pen? pen, Geometry geometry)
    {
        if (pen?.Brush is not ImageBrush imageBrush ||
            !double.IsFinite(pen.Thickness) || pen.Thickness <= 0)
            return false;

        if (_renderTarget.Backend == RenderBackend.Metal && geometry is PathGeometry metalPath)
        {
            Span<float> scratch = stackalloc float[InlineDashCapacity];
            if (!TryCreateNativeDash(pen, scratch, out var dash, out var phase)) return true;
            var commands = BuildCompoundStrokeCommands(pen, metalPath);
            if (commands.Count == 0) return true;
            if (_renderTarget.TryPushStrokePathClip(CopyPathCommands(commands), commands.Count, pen, dash, phase, _pathEdgeMode))
            {
                var paint = metalPath.GetRenderBounds(pen);
                paint = new Rect(paint.X + Offset.X, paint.Y + Offset.Y, paint.Width, paint.Height);
                try { FillImageBrushTiles(imageBrush, paint, ImageBrushClipKind.None, 0, 0, 0, 0, 0, 0); }
                finally { _renderTarget.PopClip(); }
                return true;
            }
        }
        var hasUnstrokedSegments = false;
        if (geometry is PathGeometry path)
        {
            foreach (var figure in path.Figures)
            foreach (var segment in figure.Segments)
                if (!segment.IsStroked) hasUnstrokedSegments = true;
        }

        var hasEffectiveDashes = pen.DashStyle.Dashes.Count > 0;
        if (hasEffectiveDashes)
        {
            double dashLength = 0;
            foreach (var dash in pen.DashStyle.Dashes)
            {
                if (!double.IsFinite(dash) || dash < 0) return true;
                dashLength += dash;
            }
            if (!double.IsFinite(dashLength) ||
                !double.IsFinite(pen.DashStyle.Offset)) return true;
            hasEffectiveDashes = dashLength > 0;
        }

        if (hasEffectiveDashes || hasUnstrokedSegments)
        {
            // Keep the visible centerline runs together as the brush's
            // reference box. The software vector rasterizer splits the dash
            // runs while sampling the image in that shared coordinate system.
            var centerline = geometry.GetFlattenedPathGeometry();
            if (hasUnstrokedSegments)
                centerline = FilterUnstrokedSegments(centerline);
            if (centerline.Figures.Count == 0) return true;
            var strokePen = new Pen(imageBrush, pen.Thickness)
            {
                StartLineCap = pen.StartLineCap,
                EndLineCap = pen.EndLineCap,
                DashCap = pen.DashCap,
                LineJoin = pen.LineJoin,
                MiterLimit = pen.MiterLimit,
                DashStyle = pen.DashStyle,
            };
            DrawMaskedImageBrush(imageBrush, centerline, strokePen);
            return true;
        }

        // The native brush API has no bitmap stroke. Widen the contour in the
        // same coordinate space as the fill, then use the existing path mask to
        // preserve image pixels, transforms, opacity and source updates.
        var outline = geometry.GetWidenedPathGeometry(pen);
        if (outline.Figures.Count == 0) return false;
        DrawMaskedImageBrush(imageBrush, outline);
        return true;
    }

    private static PathGeometry FilterUnstrokedSegments(PathGeometry flattened)
    {
        var visible = new PathGeometry { FillRule = flattened.FillRule };
        foreach (var figure in flattened.Figures)
        {
            var current = figure.StartPoint;
            PathFigure? run = null;
            var runs = new List<PathFigure>();
            var allStroked = true;

            void FinishRun()
            {
                if (run is null) return;
                runs.Add(run);
                run = null;
            }

            void AddEdge(Point end, bool stroked)
            {
                if (!stroked)
                {
                    allStroked = false;
                    FinishRun();
                }
                else if (end != current)
                {
                    run ??= new PathFigure { StartPoint = current, IsFilled = false };
                    run.Segments.Add(new LineSegment(end));
                }
                current = end;
            }

            foreach (var segment in figure.Segments)
            {
                if (segment is LineSegment line)
                    AddEdge(line.Point, line.IsStroked);
                else if (segment is PolyLineSegment polyline)
                    foreach (var point in polyline.Points)
                        AddEdge(point, polyline.IsStroked);
            }

            if (figure.IsClosed)
            {
                if (allStroked && run is not null)
                    run.IsClosed = true;
                else
                    AddEdge(figure.StartPoint, stroked: true);
            }
            FinishRun();

            // The implicit closing edge can connect the last visible run to
            // the first one. Keep their join at the original start point.
            if (figure.IsClosed && !allStroked && runs.Count > 1 &&
                runs[0].StartPoint == figure.StartPoint &&
                runs[^1].Segments[^1] is LineSegment lastEdge &&
                lastEdge.Point == figure.StartPoint)
            {
                var first = runs[0];
                var last = runs[^1];
                foreach (LineSegment edge in first.Segments)
                    last.Segments.Add(new LineSegment(edge.Point));
                runs.RemoveAt(0);
            }

            foreach (var visibleRun in runs) visible.Figures.Add(visibleRun);
        }
        return visible;
    }

    private long MaskRasterBytes() => _imageMaskSources.Values.Sum(source =>
        _vectorDrawingCache.TryGetValue(source.Image, out var raster) ? (long)raster.PixelWidth * raster.PixelHeight * 4 : 0);

    private static bool TryResolveVectorImageSource(ImageSource source, out Drawing? drawing, out Rect viewport, Size? concreteSize = null)
    {
        if (source is SvgImage { UsesCssViewport: true } cssSvg && concreteSize is { } size)
            source = cssSvg.ImageForViewport(size);
        switch (source)
        {
            case SvgImage { Drawing: { } svgDrawing } svg:
                drawing = svgDrawing;
                viewport = svg.Width > 0 && svg.Height > 0
                    ? new Rect(0, 0, svg.Width, svg.Height)
                    : svgDrawing.Bounds;
                return !viewport.IsEmpty && viewport.Width > 0 && viewport.Height > 0;
            case DrawingImage { Drawing: { } imageDrawing }:
                drawing = imageDrawing;
                viewport = imageDrawing.Bounds;
                return !viewport.IsEmpty && viewport.Width > 0 && viewport.Height > 0;
            default:
                drawing = null;
                viewport = Rect.Empty;
                return false;
        }
    }

    private NativeBitmap? GetOrCreateVectorNativeBitmap(
        ImageSource source, Drawing drawing, Rect viewport, int targetWidth, int targetHeight, Size? svgViewportSize = null)
    {
        targetWidth = Math.Clamp(targetWidth, 1, 4096);
        targetHeight = Math.Clamp(targetHeight, 1, 4096);
        if (_vectorDrawingCache.TryGetValue(source, out var cached) &&
            cached.RasterizedBitmap is not null &&
            cached.PixelWidth == targetWidth && cached.PixelHeight == targetHeight &&
            cached.SvgViewportSize == svgViewportSize &&
            ReferenceEquals(cached.SourceDrawing, drawing) &&
            cached.SourceGeneration == source.ContentGeneration &&
            cached.MatchesTouchedSourceGenerations())
        {
            return GetNativeBitmap(cached.RasterizedBitmap, targetWidth, targetHeight);
        }

        if (cached is not null) DropVectorRaster(source, cached);

        var sourceGeneration = source.ContentGeneration;
        var touchedSources = new HashSet<ImageSource>();
        var pixels = SoftwareVectorRasterizer.Rasterize(
            drawing, targetWidth, targetHeight, viewport, touchedSources, svgViewportSize);
        if (pixels is null) return null;

        var rasterized = BitmapImage.FromPixels(pixels, targetWidth, targetHeight, targetWidth * 4);
        List<(ImageSource Source, long Generation)>? dependencies = null;
        if (touchedSources.Count > 0)
        {
            dependencies = new List<(ImageSource, long)>(touchedSources.Count);
            foreach (var touched in touchedSources)
                dependencies.Add((touched, touched.ContentGeneration));
        }

        _vectorDrawingCache[source] = new VectorDrawingCacheEntry
        {
            RasterizedBitmap = rasterized,
            PixelWidth = targetWidth,
            PixelHeight = targetHeight,
            SvgViewportSize = svgViewportSize,
            SourceDrawing = drawing,
            SourceGeneration = sourceGeneration,
            TouchedSources = dependencies,
        };
        return GetNativeBitmap(rasterized, targetWidth, targetHeight);
    }

    /// <summary>
    /// Gets the underlying render target.
    /// </summary>
    public RenderTarget RenderTarget => _renderTarget;

    /// <summary>Gets the render context this drawing session is bound to.</summary>
    public RenderContext Context => _context;

    /// <summary>
    /// Composites an <see cref="InkLayerBitmap"/> onto the render target.
    /// Used by InkCanvas to flush its GPU-side committed-ink layer each
    /// frame after per-stroke brush shader dispatches.
    /// </summary>
    /// <remarks>
    /// <paramref name="dstX"/> / <paramref name="dstY"/> are in the
    /// caller's local coordinate space. Translate-only transforms go
    /// through the managed <see cref="Offset"/> fast-path (not the native
    /// transform stack), so every other draw method in this class adds
    /// the offset before forwarding to native — we do the same here or
    /// the bitmap lands at screen (0,0) regardless of the owning visual's
    /// position.
    /// </remarks>
    public void BlitInkLayer(InkLayerBitmap bitmap, float dstX, float dstY, float opacity = 1.0f)
    {
        if (_closed || bitmap is null || !bitmap.IsValid) return;
        if (_renderTarget is null || _renderTarget.Handle == nint.Zero) return;
        NativeMethods.RenderTargetBlitInkLayer(
            _renderTarget.Handle, bitmap.Handle,
            dstX + (float)Offset.X,
            dstY + (float)Offset.Y,
            opacity);
    }

    /// <summary>
    /// Gets or sets the current transform offset for child rendering.
    /// </summary>
    public Point Offset { get; set; }

    /// <inheritdoc />
    /// <remarks>
    /// The clip-bounds stack is maintained in SURFACE space (post-transform) by
    /// <see cref="PushClipBounds"/>: a clip pushed under a non-translate transform is
    /// mapped through the accumulated native matrix before it is intersected and
    /// stored, so every entry is in one consistent absolute space regardless of the
    /// transform depth at which it was pushed. This getter maps the top entry BACK
    /// into the current drawing (offset/screen) space via the inverse of the
    /// accumulated native matrix, so the value stays directly comparable to a child's
    /// offset-space bounds in <see cref="Visual.ShouldRenderChild"/> at ANY transform
    /// depth — restoring viewport culling for scaled/rotated subtrees (a composited
    /// RenderTransform animation no longer forces the whole subtree to re-emit every
    /// frame).
    ///
    /// This value is ONLY a managed culling hint — the native renderer (D2D/D3D12)
    /// owns the real per-transform clip — so the result is deliberately CONSERVATIVE:
    /// AABBs of transformed corners can only grow the rectangle (less culling, never
    /// wrong pixels), and a singular/non-invertible matrix falls back to <c>null</c>
    /// (no culling), so a visible child can never be discarded.
    /// </remarks>
    public Rect? CurrentClipBounds
    {
        get
        {
            // While realizing a retained layer, cull only against the layer's own
            // bounds so the whole subtree is captured (the window dirty-region clip
            // would wrongly drop in-layer content outside the current dirty rect).
            if (_layerCaptureClipBounds.HasValue)
                return MapSurfaceClipToDrawing(_layerCaptureClipBounds.Value);

            // While capturing an element for an effect (BeginEffectCapture..
            // EndEffectCapture), cull against the CAPTURE RECT instead of the
            // window dirty-region / ancestor-viewport clip: the capture
            // texture is rebuilt from scratch every frame with no "pixels
            // outside the dirty rect kept from last frame" fallback, so
            // dirty-region culling (ShouldRenderChild / DrawingReplayer's
            // AABB short-cut) would punch real holes into the content the
            // effect samples — a glow then renders a truncated silhouette
            // with a hard seam at the damage-rect edge. Content outside the
            // capture rect is different: it can never land in the offscreen
            // texture (the rect IS the texture's bounds), so culling it is
            // free — and keeps a long non-virtualized subtree under an
            // effect from re-emitting in full on every small-dirty-rect
            // frame. The override entry was stored in SURFACE space by
            // BeginEffectCapture (the exact PushClipBounds mapping), so map
            // it back through the current inverse matrix exactly like the
            // regular stack path below. (Same reasoning as
            // _layerCaptureClipBounds above; the surface-space round-trip is
            // what makes the rect comparable across nested transform depths.)
            if (_effectCaptureCullSuspendDepth > 0)
            {
                // Defensive only — Begin pushes an entry whenever it bumps the
                // depth. No entry → keep the legacy "no cull" (never wrong).
                if (_effectCaptureCullOverrideStack.Count == 0)
                    return null;

                return MapSurfaceClipToDrawing(_effectCaptureCullOverrideStack.Peek());
            }

            if (_offscreenCaptureBounds.Count > 0)
                return MapSurfaceClipToDrawing(_offscreenCaptureBounds.Peek());

            if (_clipBoundsStack.Count == 0)
                return null;

            var top = _clipBoundsStack.Peek();

            if (!top.HasValue)
                return top;
            return MapSurfaceClipToDrawing(top.Value);
        }
    }

    private Rect? MapSurfaceClipToDrawing(Rect surfaceClip)
    {
        if (_nativeTransformDepth <= 0)
            return surfaceClip;
        var matrix = new Matrix(
            _currentNativeMatrix[0], _currentNativeMatrix[1],
            _currentNativeMatrix[2], _currentNativeMatrix[3],
            _currentNativeMatrix[4], _currentNativeMatrix[5]);
        // This is only a culling hint. Singular transforms must disable it
        // rather than discard content using bounds from a different space.
        if (!matrix.TryInvert(out var inverse))
            return null;
        return TransformRectAabb(surfaceClip,
            inverse.M11, inverse.M12, inverse.M21, inverse.M22, inverse.OffsetX, inverse.OffsetY);
    }

    /// <summary>
    /// Intersects an offset/screen-space clip rectangle with the current clip-bounds
    /// stack and pushes the result, keeping every entry in one consistent SURFACE
    /// space. Under a non-translate transform the incoming rect is first mapped
    /// through the accumulated native matrix (so it is comparable to entries pushed
    /// at other transform depths); at depth 0 the matrix is identity and this is a
    /// no-op. See <see cref="CurrentClipBounds"/> for why an over-large result is
    /// always safe (the value is only a managed culling hint).
    /// </summary>
    private void PushClipBounds(Rect offsetScreenClip)
    {
        Rect surfaceClip = _nativeTransformDepth > 0
            ? TransformRectAabb(offsetScreenClip,
                _currentNativeMatrix[0], _currentNativeMatrix[1],
                _currentNativeMatrix[2], _currentNativeMatrix[3],
                _currentNativeMatrix[4], _currentNativeMatrix[5])
            : offsetScreenClip;

        Rect? effectiveClip = surfaceClip;
        if (_clipBoundsStack.Count > 0)
        {
            var parentClip = _clipBoundsStack.Peek();
            effectiveClip = parentClip.HasValue ? Rect.Intersect(parentClip.Value, surfaceClip) : surfaceClip;
        }
        _clipBoundsStack.Push(effectiveClip);
    }

    /// <summary>
    /// Returns the axis-aligned bounding box of <paramref name="r"/> transformed by
    /// the affine matrix [m11 m12 / m21 m22 / dx dy] (WPF row-vector convention:
    /// x' = x·m11 + y·m21 + dx, y' = x·m12 + y·m22 + dy). Used to map clip bounds
    /// in/out of surface space conservatively (the AABB never shrinks the region).
    /// </summary>
    private static Rect TransformRectAabb(Rect r,
        double m11, double m12, double m21, double m22, double dx, double dy)
    {
        double x0 = r.X, y0 = r.Y, x1 = r.X + r.Width, y1 = r.Y + r.Height;

        double ax = x0 * m11 + y0 * m21 + dx, ay = x0 * m12 + y0 * m22 + dy;
        double bx = x1 * m11 + y0 * m21 + dx, by = x1 * m12 + y0 * m22 + dy;
        double cx = x1 * m11 + y1 * m21 + dx, cy = x1 * m12 + y1 * m22 + dy;
        double ex = x0 * m11 + y1 * m21 + dx, ey = x0 * m12 + y1 * m22 + dy;

        double minX = Math.Min(Math.Min(ax, bx), Math.Min(cx, ex));
        double minY = Math.Min(Math.Min(ay, by), Math.Min(cy, ey));
        double maxX = Math.Max(Math.Max(ax, bx), Math.Max(cx, ex));
        double maxY = Math.Max(Math.Max(ay, by), Math.Max(cy, ey));

        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    /// <summary>
    /// Resolves omitted layout-clip edges against the currently visible drawing
    /// extent. Keeping the resulting rectangle near the render target avoids the
    /// float cancellation caused by encoding a half-plane as a billion-pixel rect.
    /// </summary>
    internal static Rect ResolveBoundsClip(Rect bounds, ClipEdges edges, Rect limit)
    {
        if (bounds.IsEmpty || edges == ClipEdges.All || limit.IsEmpty)
        {
            return bounds;
        }

        var left = (edges & ClipEdges.Left) != 0
            ? bounds.Left
            : Math.Min(bounds.Left, limit.Left);
        var top = (edges & ClipEdges.Top) != 0
            ? bounds.Top
            : Math.Min(bounds.Top, limit.Top);
        var right = (edges & ClipEdges.Right) != 0
            ? bounds.Right
            : Math.Max(bounds.Right, limit.Right);
        var bottom = (edges & ClipEdges.Bottom) != 0
            ? bounds.Bottom
            : Math.Max(bounds.Bottom, limit.Bottom);

        return new Rect(left, top, right - left, bottom - top);
    }

    private Rect GetBoundsClipLimit()
    {
        var current = CurrentClipBounds;
        if (current is { IsEmpty: false } currentBounds)
        {
            return currentBounds;
        }

        var viewport = new Rect(
            0,
            0,
            _renderTarget.Width / _renderTarget.DpiScaleX,
            _renderTarget.Height / _renderTarget.DpiScaleY);
        if (_nativeTransformDepth <= 0)
        {
            return viewport;
        }

        var matrix = new Jalium.UI.Media.Matrix(
            _currentNativeMatrix[0], _currentNativeMatrix[1],
            _currentNativeMatrix[2], _currentNativeMatrix[3],
            _currentNativeMatrix[4], _currentNativeMatrix[5]);
        return matrix.TryInvert(out var inverse)
            ? TransformRectAabb(
                viewport,
                inverse.M11, inverse.M12, inverse.M21, inverse.M22,
                inverse.OffsetX, inverse.OffsetY)
            : viewport;
    }

    // ── ILayerCompositingDrawingContext (retained GPU layer fast path) ──

    /// <inheritdoc />
    public DpiScale RetainedLayerRasterScale => new(
        _renderTarget?.DpiScaleX ?? 1, _renderTarget?.DpiScaleY ?? 1);

    /// <inheritdoc />
    public bool SupportsRetainedLayers
    {
        get
        {
            if (s_retainedLayersDisabled) return false;
            if (_supportsRetainedLayers is bool cached) return cached;
            bool ok = _renderTarget != null && _renderTarget.Handle != nint.Zero
                && NativeMethods.RenderTargetSupportsRetainedLayers(_renderTarget.Handle) != 0;
            _supportsRetainedLayers = ok;
            return ok;
        }
    }

    /// <inheritdoc />
    public nint BeginLayerCapture(nint existingLayer, Rect worldBounds)
        => BeginLayerCaptureCore(existingLayer, worldBounds, 0);

    /// <inheritdoc />
    public nint BeginLayerCapture(nint existingLayer, Rect worldBounds, Transform? transform,
        double originX, double originY)
    {
        if (_renderTarget?.Backend is not (RenderBackend.Metal or RenderBackend.Software))
            return BeginLayerCapture(existingLayer, worldBounds);
        if (_closed || _inLayerCapture || _nativeTransformDepth > 0 || _opacityDepth > 0)
            return 0;
        var before = Offset;
        bool pushed = transform is not null;
        if (pushed) ((ITransformDrawingContext)this).PushTransform(transform!, originX, originY);
        nint layer;
        try
        {
            var capture = new Rect(worldBounds.X + Offset.X - before.X,
                worldBounds.Y + Offset.Y - before.Y, worldBounds.Width, worldBounds.Height);
            layer = BeginLayerCaptureCore(existingLayer, capture, _nativeTransformDepth);
        }
        catch
        {
            if (pushed) ((ITransformDrawingContext)this).PopTransform();
            throw;
        }
        if (layer == 0)
        {
            if (pushed) ((ITransformDrawingContext)this).PopTransform();
        }
        else _layerCaptureTransformPushed = pushed;
        return layer;
    }

    private nint BeginLayerCaptureCore(nint existingLayer, Rect worldBounds, int ownedTransformDepth)
    {
        if (_closed || _inLayerCapture || _offscreenCaptureBounds.Count > 0) return 0;
        if (!SupportsRetainedLayers) return 0;
        // An ancestor non-translate transform or opacity would bake into the
        // captured content (the composite re-applies them) — fall back instead.
        if (_nativeTransformDepth != ownedTransformDepth || _opacityDepth > 0) return 0;
        if (worldBounds.Width <= 0 || worldBounds.Height <= 0) return 0;
        if (_renderTarget == null || _renderTarget.Handle == nint.Zero) return 0;

        nint layer = NativeMethods.RenderTargetRealizeLayerBegin(
            _renderTarget.Handle, existingLayer,
            (float)worldBounds.X, (float)worldBounds.Y,
            (float)worldBounds.Width, (float)worldBounds.Height);
        if (layer == 0) return 0;

        _inLayerCapture = true;
        // D3D12 captures on the physical pixel grid. Use its actual origin for
        // culling and nested-transform compensation, not the fractional layout
        // origin; the native layer retains the padding for later composites.
        _layerCaptureClipBounds = _renderTarget.Backend == RenderBackend.D3D12
            ? ComputeScreenEffectCaptureRect(worldBounds, Matrix.Identity,
                _renderTarget.DpiScaleX, _renderTarget.DpiScaleX)
            : worldBounds;
        _offscreenCaptureBounds.Push(_layerCaptureClipBounds.Value);
        return layer;
    }

    /// <inheritdoc />
    public void EndLayerCapture(nint layer)
    {
        if (_closed || !_inLayerCapture) return;
        if (_renderTarget != null && _renderTarget.Handle != nint.Zero)
            NativeMethods.RenderTargetRealizeLayerEnd(_renderTarget.Handle, layer);
        _inLayerCapture = false;
        _layerCaptureClipBounds = null;
        _offscreenCaptureBounds.Pop();
        if (_layerCaptureTransformPushed)
        {
            _layerCaptureTransformPushed = false;
            ((ITransformDrawingContext)this).PopTransform();
        }
    }

    /// <inheritdoc />
    public void CompositeLayer(nint layer, Rect worldBounds, double opacity,
        Transform? transform, double originX, double originY)
    {
        if (_closed || layer == 0) return;
        if (_renderTarget == null || _renderTarget.Handle == nint.Zero) return;
        Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.DRAW_COMPOSITE);

        // Apply the live RenderTransform exactly as the normal child path would
        // (the caller has already set Offset = childOffset). Opacity is passed to
        // the composite directly (AddBitmap folds in ambient opacity), so it is
        // NOT pushed here.
        //
        // A pure TranslateTransform (the RenderTransformOrigin-free case, i.e. the
        // overwhelmingly common slide / reorder / follow-the-pointer animation) is NOT
        // pushed onto the native matrix stack: PushTransform(Transform) folds it into the
        // managed Offset fast path, which every regular draw op honours by adding Offset to
        // its coordinates before crossing into native. worldBounds, however, is already an
        // absolute (childOffset-based) rectangle and was handed straight to native, so the
        // translation silently vanished: the cached layer was composited at the element's
        // UN-translated slot while dirty tracking (GetDirtyRenderBounds) and child culling
        // (ShouldRenderChild) both followed the translated one. Symptom: a TranslateTransform-
        // animated container does not move at all, and neighbours it passes over get
        // partially erased (they are culled against the translated bounds yet drawn — if at
        // all — at the stale position). Fold the Offset delta produced by the push into the
        // composite rectangle so the quad lands where the element's ink is accounted for;
        // non-translate transforms still travel through the native matrix and see no delta.
        var offsetBeforePush = Offset;
        bool pushed = false;
        if (transform != null)
        {
            ((ITransformDrawingContext)this).PushTransform(transform, originX, originY);
            pushed = true;
        }
        var translateX = Offset.X - offsetBeforePush.X;
        var translateY = Offset.Y - offsetBeforePush.Y;

        NativeMethods.RenderTargetCompositeLayer(
            _renderTarget.Handle, layer,
            (float)(worldBounds.X + translateX), (float)(worldBounds.Y + translateY),
            (float)worldBounds.Width, (float)worldBounds.Height,
            (float)opacity);
        LastCompositedLayerRectForTests = new Rect(
            worldBounds.X + translateX, worldBounds.Y + translateY, worldBounds.Width, worldBounds.Height);
        CompositedLayerCountForTests++;

        if (pushed)
            ((ITransformDrawingContext)this).PopTransform();
    }

    /// <summary>Screen-space rectangle handed to native by the most recent <see cref="CompositeLayer"/> (tests).</summary>
    internal Rect LastCompositedLayerRectForTests { get; private set; }

    /// <summary>Number of <see cref="CompositeLayer"/> calls that reached native on this context (tests).</summary>
    internal int CompositedLayerCountForTests { get; private set; }

    /// <summary>
    /// The owning thread's frame prologue. Destroys retained layers queued by
    /// <see cref="Visual"/> (idle-eviction / detach happen without a render
    /// context) so the GPU textures are released promptly through the
    /// fence-gated native graveyard, applies the bitmap-cache evictions other
    /// threads queued, and re-arms the per-frame effect-capture self-heal.
    /// </summary>
    /// <remarks>
    /// Every host that owns a context calls this once per frame BEFORE it draws
    /// (<c>Window</c> on both the inline and render-thread paths,
    /// <c>PopupWindow</c>, <c>DockIndicatorWindow</c>), which is what makes it
    /// the one place where "this must happen on the thread that owns the caches,
    /// before anything reads them" can be honoured for all of them at once.
    /// </remarks>
    internal void DrainPendingRetainedLayers()
    {
        // First, because it is the only step here that must precede every cache READ this frame,
        // and because it is the only one that does not need a live render target: a context whose
        // RT handle is momentarily zero still has to retire the uploads other threads asked it to
        // drop, or the request is silently lost until the next raise.
        DrainPendingCacheEvictions();

        // Per-frame self-heal for the effect-capture cull override: if a render
        // exception unwound past an open BeginEffectCapture (Visual.RenderDirect
        // has no try/finally and the window's catch-all keeps the process alive),
        // the counter would stay pinned > 0 on this POOLED context and clamp
        // clip-bounds culling to a stale capture rect for every subsequent frame
        // — an invisible, permanent correctness/performance cliff. A frame can
        // never legitimately start with an open capture, so zero both here (the
        // native side has the symmetric guard in ResetGpuReplay).
        _effectCaptureCullSuspendDepth = 0;
        _effectCaptureCullOverrideStack.Clear();
        _effectCaptureFrameStack.Clear();
        _lastEndedEffectCapture = default;
        _inLayerCapture = false;
        _layerCaptureClipBounds = null;
        _offscreenCaptureBounds.Clear();
        _transitionCaptureScopes.Clear();
        Array.Clear(_suppressedTransitionSlots);
        _effectCaptureSuppressions.Clear();
        if (_renderTarget == null || _renderTarget.Handle == nint.Zero) return;
        while (Visual.TryDequeuePendingLayerDestroy(out nint h))
        {
            if (h != 0) _renderTarget.DestroyRetainedLayer(h);
        }
    }

    /// <summary>
    /// Downgrade ONLY the snapshot/background-sampling effects (backdrop filter +
    /// LiquidGlass refraction) to their cheap flat fallbacks. Set true during live
    /// resize (_isSizing): the background snapshot lags the in-flight resized buffer,
    /// so the real refraction samples the wrong screen region and the glass content
    /// appears displaced ("outside the panel"). Glow/shadow effects are element-capture
    /// based (not snapshot based) and are unaffected — they keep rendering fully.
    /// </summary>
    internal bool SimplifyBackdropEffects { get; set; }

    /// <summary>
    /// Draw element content directly instead of redirecting every shadow, glow,
    /// blur, or custom effect through the renderer-wide offscreen surface. Live
    /// window resize enables this policy because those shared surfaces otherwise
    /// serialize effect-heavy frames behind the previous GPU fence. The window
    /// schedules a normal full frame when resizing ends, so the visual downgrade
    /// exists only while the pointer is moving.
    /// </summary>
    internal bool SimplifyElementEffects { get; set; }

    bool IEffectDrawingContext.IsElementEffectCaptureEnabled =>
        !SimplifyElementEffects;

    bool IEffectDrawingContext.SupportsCssShadowLayers =>
        !SimplifyElementEffects && _renderTarget.SupportsCssShadowLayers();

    bool IEffectDrawingContext.SupportsCssTextShadowsOnly =>
        !SimplifyElementEffects;

    // DrawingRecorder replay can contain explicit Begin/End effect commands
    // even when Visual itself observes the policy above. Track those suppressed
    // scopes so their content stays on the main target and the replay remains
    // balanced without entering the native capture pipeline.
    private readonly Stack<bool> _effectCaptureSuppressions = new();

    /// <summary>
    /// Begins batching ellipse draw calls. While batching is active, DrawEllipse calls
    /// with solid color brushes are accumulated and flushed as a single native call.
    /// </summary>
    public void BeginEllipseBatch(int estimatedCount = 256)
    {
        if (_isEllipseBatching) return;
        _isEllipseBatching = true;
        _ellipseBatchCount = 0;
        var bufferSize = estimatedCount * 5;
        if (_ellipseBatchBuffer == null || _ellipseBatchBuffer.Length < bufferSize)
            _ellipseBatchBuffer = new float[bufferSize];
    }

    /// <summary>
    /// Flushes all accumulated ellipses as a single native batch call.
    /// </summary>
    public void EndEllipseBatch()
    {
        if (!_isEllipseBatching) return;
        _isEllipseBatching = false;

        if (_ellipseBatchCount > 0 && _ellipseBatchBuffer != null)
        {
            _renderTarget.FillEllipseBatch(_ellipseBatchBuffer, (uint)_ellipseBatchCount);
            _ellipseBatchCount = 0;
        }
    }

    /// <summary>
    /// Installs <c>MediaRenderCacheHost</c> into <c>Visual.RenderCacheHost</c>
    /// on first use of this type. Kept on the drawing-context class — which
    /// is guaranteed to be loaded before any render happens — so the
    /// retained-mode cache is live for every frame without requiring a
    /// dedicated startup hook in each app entry point.
    /// </summary>
    static RenderTargetDrawingContext()
    {
        Jalium.UI.Media.Rendering.MediaRenderCacheHost.Bootstrap();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RenderTargetDrawingContext"/> class.
    /// </summary>
    /// <param name="renderTarget">The render target to draw on.</param>
    /// <param name="context">The render context for creating resources.</param>
    public RenderTargetDrawingContext(RenderTarget renderTarget, RenderContext context)
    {
        _renderTarget = renderTarget ?? throw new ArgumentNullException(nameof(renderTarget));
        _context = context ?? throw new ArgumentNullException(nameof(context));

        // Subscribe to GPU bitmap eviction requests so the idle-resource
        // reclaimer can free this context's NativeBitmap upload of a source
        // when the owning element has been off-screen long enough.
        _gpuEvictionHandler = OnGpuCacheEvictionRequested;
        ImageSource.GpuCacheEvictionRequested += _gpuEvictionHandler;

        // And to raster replacement, which is a different statement: eviction says "release this
        // memory, the bytes are still correct", RasterChanged says "these bytes are WRONG".
        // A deferred bitmap publishing a bigger bucket keeps its reference identity, and this
        // cache is keyed on exactly that identity, so without this leg the upgrade decode runs in
        // full and the screen never changes.
        //
        // Neither handler touches the caches inline — both only QUEUE the source. See
        // _pendingCacheEvictions for the ownership argument.
        _rasterChangedHandler = OnImageRasterChanged;
        ImageSource.RasterChanged += _rasterChangedHandler;
    }

    private readonly Action<ImageSource> _gpuEvictionHandler;
    private readonly Action<ImageSource> _rasterChangedHandler;

    // Sources whose cached upload is to be dropped: enqueued by whichever thread RAISED the
    // eviction, applied by the thread that OWNS this context.
    //
    // Both events are bare synchronous invokes on the raising thread, and their raisers are the
    // decode publish, the animated-substitute swap and every source assignment — delivered on the
    // main dispatcher. But the main dispatcher does not own this context: whenever the render
    // thread is running (the default on Windows/D3D12) it exclusively owns creation, drawing and
    // the cache trim, and it is inside GetNativeBitmap — TryGetValue, in-place entry mutation,
    // indexer insert, a non-atomic _bitmapCacheBytes read-modify-write and an ENUMERATING trim
    // loop — over these very dictionaries at exactly the moment a publish lands. Evicting inline
    // from the raising thread is therefore a second writer to a plain Dictionary plus a Dispose of
    // a native texture the render thread is about to sample: the "native brush use-after-free +
    // Dictionary corruption" pair that Window's render-thread ownership rule exists to prevent.
    // Neither leg is observable when it happens — the notifier catches per item and the render
    // loop discards the frame — so it presents as an image that is wrong on some machines with
    // nothing logged, which is the whole failure class this pipeline work exists to remove.
    //
    // Deferring by one frame is sound because the event is not the correctness mechanism: the
    // ContentGeneration compare in GetNativeBitmap already re-uploads a replaced raster on the very
    // next draw with no event at all. What the event buys is PROMPT release of the superseded
    // texture, and prompt is not weakened here — the same notifier drain that raises it also raises
    // ContentChangedBatchCompleted, which is what schedules the frame that applies it. Only the
    // idle reclaimer, which asks for no repaint of its own, now waits for whatever frame comes
    // next; it is asking to give memory back, so a late release costs nothing.
    private readonly object _pendingCacheEvictionLock = new();
    // A set, not a list: the bucket ladder publishes several times per image, and each publish
    // raises once. Collapsing them keeps the drain proportional to distinct sources.
    private readonly HashSet<ImageSource> _pendingCacheEvictions = new();
    // Fast-path flag so an idle frame does not take the lock. Only ever written under the lock;
    // a read that races a raise costs one frame of delay and can never lose an eviction, because
    // the flag stays set until a drain clears it under that same lock.
    private volatile bool _hasPendingCacheEvictions;

    /// <summary>
    /// Queues the reclaimer's request to release this context's upload of <paramref name="source"/>.
    /// </summary>
    private void OnGpuCacheEvictionRequested(ImageSource source) => QueueCacheEviction(source);

    /// <summary>
    /// Queues the drop of this context's upload of a source whose pixels were replaced under a
    /// reference-equal identity, so the next draw re-uploads from the new raster instead of
    /// re-serving the superseded one.
    /// </summary>
    /// <remarks>
    /// Belt and braces with the generation compare in <see cref="GetNativeBitmap"/>: that compare
    /// is what guarantees CORRECTNESS on the very next draw even if this event is never delivered,
    /// while this handler is what releases the superseded GPU texture promptly rather than leaving
    /// it resident until the trim pass notices. That is precisely why it is safe to defer the drop
    /// to the owning thread's next frame instead of doing it here, on the raiser's thread.
    /// </remarks>
    private void OnImageRasterChanged(ImageSource source) => QueueCacheEviction(source);

    /// <summary>
    /// Records that <paramref name="source"/>'s cached upload must be dropped. Callable from ANY
    /// thread; touches nothing but the pending set.
    /// </summary>
    private void QueueCacheEviction(ImageSource source)
    {
        if (source is null) return;

        lock (_pendingCacheEvictionLock)
        {
            // Racy read of _closed, deliberately: losing the race merely leaves one reference in a
            // set that Close() has already abandoned, and the drain that would act on it no longer
            // runs. Reading it inside the lock keeps it ordered against Close()'s own Clear.
            if (_closed) return;

            _pendingCacheEvictions.Add(source);
            _hasPendingCacheEvictions = true;
        }
    }

    /// <summary>
    /// Applies the evictions queued by other threads. Must run on the thread that owns this
    /// context, and does so as the first step of that thread's frame — see
    /// <see cref="DrainPendingRetainedLayers"/>.
    /// </summary>
    private void DrainPendingCacheEvictions()
    {
        if (!_hasPendingCacheEvictions) return;

        ImageSource[] evictions;
        lock (_pendingCacheEvictionLock)
        {
            var count = _pendingCacheEvictions.Count;
            _hasPendingCacheEvictions = false;
            if (count == 0) return;

            evictions = new ImageSource[count];
            _pendingCacheEvictions.CopyTo(evictions);
            _pendingCacheEvictions.Clear();
        }

        foreach (var source in evictions)
        {
            try
            {
                DropCachedUploadOf(source);
            }
            catch (Exception ex)
            {
                // One bad source must not cost the others their eviction, and must NOT escape into
                // the frame: this runs at the top of Replay, where a throw is swallowed by the
                // render loop's catch-all and would discard every frame for as long as the entry
                // kept failing — a permanently black window from a texture-release fault. Reported
                // through the Release-live channel rather than swallowed; the entry is already out
                // of the dictionary by the time Dispose can throw, so the cache stays coherent and
                // only the native handle leaks.
                ImageDiagnostics.DecodeFailed(
                    DescribeImageSource(source), "gpu cache eviction", ex);
            }
        }
    }

    /// <summary>
    /// Drops this context's upload of <paramref name="source"/> and any vector raster derived from
    /// it. Owning thread only — reached solely from <see cref="DrainPendingCacheEvictions"/>.
    /// </summary>
    private void DropCachedUploadOf(ImageSource source)
    {
        // The bitmap cache is keyed by ImageSource reference identity, so a
        // direct lookup is enough — no scan needed. RemoveBitmapCacheEntry
        // disposes the NativeBitmap (which calls jalium_bitmap_destroy on the
        // GPU texture) and accounts for the freed bytes.
        if (_bitmapCache.TryGetValue(source, out var entry))
        {
            RemoveBitmapCacheEntry(source, entry);
        }

        // Also drop any rasterized vector-drawing slot keyed on this source —
        // it was uploaded as a NativeBitmap via the same pipeline.
        if (_vectorDrawingCache.TryGetValue(source, out var vector))
        {
            DropVectorRaster(source, vector);
        }

        // ...and every slot whose raster was rasterized FROM this source. A DrawingImage keeps its
        // own identity while the bitmap inside it publishes under a different one, so the key
        // lookup above cannot see that relationship; the dependency set recorded at rasterization
        // time is what does. A linear scan is right here: the dictionary holds one entry per vector
        // source drawn into this window (single digits), a drop runs once per publish rather than
        // per frame, and a reverse index would have to be unwound on every eviction path to avoid
        // rooting dead sources.
        if (_vectorDrawingCache.Count != 0)
        {
            List<ImageSource>? dependents = null;
            foreach (var kvp in _vectorDrawingCache)
            {
                if (kvp.Value.DependsOn(source))
                {
                    (dependents ??= []).Add(kvp.Key);
                }
            }

            if (dependents is not null)
            {
                foreach (var key in dependents)
                {
                    if (_vectorDrawingCache.TryGetValue(key, out var dependent))
                    {
                        DropVectorRaster(key, dependent);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Removes one vector-raster slot and the GPU upload of the bitmap it produced.
    /// </summary>
    private void DropVectorRaster(ImageSource key, VectorDrawingCacheEntry entry)
    {
        if (entry.RasterizedBitmap != null &&
            _bitmapCache.TryGetValue(entry.RasterizedBitmap, out var rasterEntry))
        {
            RemoveBitmapCacheEntry(entry.RasterizedBitmap, rasterEntry);
        }

        _vectorDrawingCache.Remove(key);
    }

    private static (float RadiusX, float RadiusY) NormalizeRoundedRectRadii(float width, float height, double radiusX, double radiusY)
    {
        static double Sanitize(double radius) =>
            double.IsFinite(radius) && radius > 0 ? radius : 0;

        var halfWidth = Math.Max(0f, width) / 2f;
        var halfHeight = Math.Max(0f, height) / 2f;
        var normalizedRadiusX = (float)Math.Min(Sanitize(radiusX), halfWidth);
        var normalizedRadiusY = (float)Math.Min(Sanitize(radiusY), halfHeight);
        return (normalizedRadiusX, normalizedRadiusY);
    }

    private static (float TL, float TR, float BR, float BL) NormalizePerCornerRadii(
        float width, float height, double tl, double tr, double br, double bl)
    {
        static double Sanitize(double radius) =>
            double.IsFinite(radius) && radius > 0 ? radius : 0;

        var halfMin = Math.Max(0f, Math.Min(width, height)) / 2f;
        return (
            (float)Math.Min(Sanitize(tl), halfMin),
            (float)Math.Min(Sanitize(tr), halfMin),
            (float)Math.Min(Sanitize(br), halfMin),
            (float)Math.Min(Sanitize(bl), halfMin));
    }

    private void FillTransientOverlay(float x, float y, float width, float height, float radiusX, float radiusY,
        float r, float g, float b, float a)
    {
        if (width <= 0 || height <= 0 || a <= 0) return;

        using var brush = _context.CreateSolidBrush(r, g, b, a);
        if (radiusX > 0 || radiusY > 0)
        {
            _renderTarget.FillRoundedRectangle(x, y, width, height, radiusX, radiusY, brush);
        }
        else
        {
            _renderTarget.FillRectangle(x, y, width, height, brush);
        }
    }

    private void DrawSimplifiedBackdropEffect(float x, float y, float width, float height,
        CornerRadius cornerRadius, IBackdropEffect effect)
    {
        var normalizedCornerRadius = cornerRadius.Normalize(width, height);
        float radiusX = (float)Math.Max(normalizedCornerRadius.TopLeft, normalizedCornerRadius.TopRight);
        float radiusY = (float)Math.Max(normalizedCornerRadius.TopLeft, normalizedCornerRadius.BottomLeft);

        uint tintColorArgb = effect.TintColorArgb;
        float overlayAlpha = Math.Clamp(effect.TintOpacity > 0 ? effect.TintOpacity : 0.14f, 0.08f, 0.45f);
        float r = 0.12f;
        float g = 0.12f;
        float b = 0.12f;

        if (tintColorArgb != 0)
        {
            r = ((tintColorArgb >> 16) & 0xFF) / 255f;
            g = ((tintColorArgb >> 8) & 0xFF) / 255f;
            b = (tintColorArgb & 0xFF) / 255f;
        }

        FillTransientOverlay(x, y, width, height, radiusX, radiusY, r, g, b, overlayAlpha);
    }

    private static float SnapCoordinate(double value)
    {
        // Pixel snapping is disabled: render coordinates pass through unchanged.
        // The native renderer does sub-pixel AA, so fractional positions render
        // cleanly. Previously this locked values already sitting on an integer or
        // half-pixel boundary to a hard device-pixel edge; with snapping off they
        // render at their exact position (mild AA at rest, smooth sub-pixel motion
        // when animated).
        return double.IsFinite(value) ? (float)value : 0f;
    }

    private static bool TryCreateNativeDash(Pen pen, Span<float> scratch, out ReadOnlySpan<float> pattern,
        out float offset)
    {
        pattern = default;
        offset = 0;
        var dashStyle = pen.DashStyle;
        var dashes = dashStyle.Dashes;
        if (dashes.Count == 0) return true;
        if (dashes.Count > int.MaxValue / 2) return false;

        Span<float> nativeDashes = dashes.Count <= scratch.Length ? scratch[..dashes.Count] : new float[dashes.Count];
        double cycleLength = 0;
        for (int i = 0; i < dashes.Count; i++)
        {
            double dash = dashes[i] * pen.Thickness;
            if (!double.IsFinite(dash) || dash < 0 || dash > float.MaxValue)
                return false;
            nativeDashes[i] = (float)dash;
            cycleLength += dash;
        }
        if (!double.IsFinite(cycleLength)) return false;
        if (cycleLength == 0) return true;

        if ((dashes.Count & 1) != 0) cycleLength *= 2;
        double phase = dashStyle.Offset * pen.Thickness;
        if (!double.IsFinite(phase) || !double.IsFinite(cycleLength)) return false;
        phase %= cycleLength;
        if (Math.Abs(phase) > float.MaxValue) return false;
        pattern = nativeDashes;
        offset = (float)phase;
        return true;
    }

    /// <inheritdoc />
    public override void DrawLine(Pen pen, Point point0, Point point1)
    {
        if (_closed || pen?.Brush == null ||
            !double.IsFinite(pen.Thickness) || pen.Thickness <= 0) return;

        if (pen.Brush is ImageBrush && TryDrawImageBrushStroke(pen, new LineGeometry(point0, point1))) return;

        var lineBounds = new Rect(Math.Min(point0.X, point1.X), Math.Min(point0.Y, point1.Y),
            Math.Abs(point1.X - point0.X), Math.Abs(point1.Y - point0.Y));
        if (pen.Brush is not GradientBrush svgGradient || !GradientPaintCoordinates.UsesUnitBox(svgGradient))
            lineBounds.Inflate(pen.Thickness / 2, pen.Thickness / 2);
        var brush = GetNativeStrokeBrush(pen, (float)(lineBounds.X + Offset.X), (float)(lineBounds.Y + Offset.Y),
            (float)lineBounds.Width, (float)lineBounds.Height);
        if (brush == null) return;

        var x0 = SnapCoordinate(point0.X + Offset.X);
        var y0 = SnapCoordinate(point0.Y + Offset.Y);
        var x1 = SnapCoordinate(point1.X + Offset.X);
        var y1 = SnapCoordinate(point1.Y + Offset.Y);
        var thickness = (float)pen.Thickness;
        ReadOnlySpan<float> commands = stackalloc float[] { 0f, x1, y1 };

        // Use the same native path stroker as other dashed geometry. It owns
        // odd-pattern repetition, phase normalization and dash-cap geometry;
        // splitting here made large negative offsets disappear and all-zero
        // arrays loop forever.
        if (pen.DashStyle.Dashes.Count > 0)
        {
            Span<float> scratch = stackalloc float[InlineDashCapacity];
            if (!TryCreateNativeDash(pen, scratch, out var nativeDashes, out var offset)) return;
            if (!nativeDashes.IsEmpty)
            {
                _renderTarget.StrokePathSpan(x0, y0, commands, brush, thickness,
                    closed: false, lineJoin: (int)pen.LineJoin,
                    miterLimit: (float)pen.MiterLimit, lineCap: GetNativeLineDashCap(pen.DashCap),
                    dashPattern: nativeDashes, dashOffset: offset);
                return;
            }
        }

        // The primitive line API has no cap metadata. SVG's default butt caps
        // and explicit square caps must use the full stroke contract too.
        _renderTarget.StrokePathSpan(x0, y0, commands, brush, thickness,
            closed: false, lineJoin: (int)pen.LineJoin, miterLimit: (float)pen.MiterLimit,
            lineCap: (int)pen.StartLineCap);
    }

    private void DrawLayeredBackground<TState>(CssLayeredBackgroundBrush layers, Rect bounds, TState state,
        Action<RenderTargetDrawingContext, Brush?, TState> draw)
    {
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) return;
        var capture = bounds;
        capture.Offset(Offset.X, Offset.Y);
        var groupNeeded = layers.Opacity != 1 || layers.BlendMode != CssBlendMode.Normal;
        for (var item = layers.Bottom as CssLayeredBackgroundBrush; item is not null; item = item.Bottom as CssLayeredBackgroundBrush)
            groupNeeded |= item.BlendMode != CssBlendMode.Normal;
        using var group = groupNeeded
            ? CssBlendGroup.Begin(this, capture, CssBlendMode.Normal, "background-blend-mode") : null;
        if (layers.Bottom is CssLayeredBackgroundBrush bottom) DrawLayeredBackground(bottom, bounds, state, draw);
        else draw(this, layers.Bottom, state);
        using (var image = layers.BlendMode != CssBlendMode.Normal
            ? CssBlendGroup.Begin(this, capture, layers.BlendMode, "background-blend-mode") : null)
        {
            draw(this, layers.Top, state);
            image?.Complete();
        }
        group?.Complete(layers.Opacity);
    }

    /// <inheritdoc />
    public override void DrawRectangle(Brush? brush, Pen? pen, Rect rectangle)
    {
        if (_closed) return;
        if (brush is CssLayeredBackgroundBrush layers)
        {
            DrawLayeredBackground(layers, rectangle, rectangle,
                static (context, value, rect) => context.DrawRectangle(value, null, rect));
            if (pen is not null) DrawRectangle(null, pen, rectangle);
            return;
        }
        Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.DRAW_RECT2);

        // Preserve intentional half-pixel alignment for odd-width strokes.
        var x = SnapCoordinate(rectangle.X + Offset.X);
        var y = SnapCoordinate(rectangle.Y + Offset.Y);
        var width = (float)rectangle.Width;
        var height = (float)rectangle.Height;

        // Fill
        if (brush != null && !TryFillRectangleAsImageBrush(brush, x, y, width, height))
        {
            var nativeBrush = GetNativeBrush(brush, x, y, width, height);
            if (nativeBrush != null)
            {
                _renderTarget.FillRectangle(x, y, width, height, nativeBrush);
            }
        }

        // Stroke – snap all four edges so the stroke is uniform on every side.
        // The fill keeps the original width/height to avoid shrinking backgrounds.
        if (pen?.Brush != null)
        {
            if (pen.Brush is ImageBrush && TryDrawImageBrushStroke(pen, new RectangleGeometry(rectangle))) return;
            if (pen.DashStyle.Dashes.Count > 0)
            {
                DrawPathFigureNative(null, pen,
                    CssRoundedRectangleGeometry.Figure(rectangle, default),
                    FillRule.Nonzero, rectangle);
                return;
            }
            var strokeRight = SnapCoordinate(rectangle.X + rectangle.Width + Offset.X);
            var strokeBottom = SnapCoordinate(rectangle.Y + rectangle.Height + Offset.Y);
            var strokeW = strokeRight - x;
            var strokeH = strokeBottom - y;
            var strokeBrush = GetNativeStrokeBrush(pen, x, y, strokeW, strokeH);
            if (strokeBrush != null)
            {
                _renderTarget.DrawRectangle(x, y, strokeW, strokeH, strokeBrush, (float)pen.Thickness);
            }
        }
    }

    /// <inheritdoc />
    public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rectangle, double radiusX, double radiusY)
    {
        if (_closed) return;
        if (brush is CssLayeredBackgroundBrush layers)
        {
            DrawLayeredBackground(layers, rectangle, (rectangle, radiusX, radiusY),
                static (context, value, shape) => context.DrawRoundedRectangle(value, null, shape.rectangle, shape.radiusX, shape.radiusY));
            if (pen is not null) DrawRoundedRectangle(null, pen, rectangle, radiusX, radiusY);
            return;
        }

        // Preserve intentional half-pixel alignment for odd-width strokes.
        var x = SnapCoordinate(rectangle.X + Offset.X);
        var y = SnapCoordinate(rectangle.Y + Offset.Y);
        var width = (float)rectangle.Width;
        var height = (float)rectangle.Height;
        var (rx, ry) = NormalizeRoundedRectRadii(width, height, radiusX, radiusY);

        // Fill
        if (brush != null && !TryFillRoundedRectangleAsImageBrush(brush, x, y, width, height, rx, ry))
        {
            var nativeBrush = GetNativeBrush(brush, x, y, width, height);
            if (nativeBrush != null)
            {
                _renderTarget.FillRoundedRectangle(x, y, width, height, rx, ry, nativeBrush);
            }
        }

        // Stroke – snap all four edges so the stroke is uniform on every side.
        // The fill keeps the original width/height to avoid shrinking backgrounds.
        if (pen?.Brush != null)
        {
            if (pen.Brush is ImageBrush && TryDrawImageBrushStroke(pen,
                    new RectangleGeometry(rectangle, radiusX, radiusY))) return;
            var strokeRight = SnapCoordinate(rectangle.X + rectangle.Width + Offset.X);
            var strokeBottom = SnapCoordinate(rectangle.Y + rectangle.Height + Offset.Y);
            var strokeW = strokeRight - x;
            var strokeH = strokeBottom - y;
            var (strokeRx, strokeRy) = NormalizeRoundedRectRadii(strokeW, strokeH, radiusX, radiusY);
            if (pen.DashStyle.Dashes.Count > 0)
            {
                var radius = new Size(strokeRx, strokeRy);
                DrawPathFigureNative(null, pen,
                    CssRoundedRectangleGeometry.Figure(rectangle,
                        new CssUsedBorderRadii(radius, radius, radius, radius)),
                    FillRule.Nonzero, rectangle);
                return;
            }
            var strokeBrush = GetNativeStrokeBrush(pen, x, y, strokeW, strokeH);
            if (strokeBrush != null)
            {
                _renderTarget.DrawRoundedRectangle(x, y, strokeW, strokeH, strokeRx, strokeRy, strokeBrush, (float)pen.Thickness);
            }
        }
    }

    /// <summary>
    /// Draws a rounded rectangle with per-corner radii using native SDF rendering.
    /// </summary>
    public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rectangle, CornerRadius cornerRadius)
    {
        if (_closed) return;
        if (brush is CssLayeredBackgroundBrush layers)
        {
            DrawLayeredBackground(layers, rectangle, (rectangle, cornerRadius),
                static (context, value, shape) => context.DrawRoundedRectangle(value, null, shape.rectangle, shape.cornerRadius));
            if (pen is not null) DrawRoundedRectangle(null, pen, rectangle, cornerRadius);
            return;
        }

        var x = SnapCoordinate(rectangle.X + Offset.X);
        var y = SnapCoordinate(rectangle.Y + Offset.Y);
        var width = (float)rectangle.Width;
        var height = (float)rectangle.Height;
        var maxR = Math.Min(width, height) / 2f;
        var tl = (float)Math.Min(cornerRadius.TopLeft, maxR);
        var tr = (float)Math.Min(cornerRadius.TopRight, maxR);
        var br = (float)Math.Min(cornerRadius.BottomRight, maxR);
        var bl = (float)Math.Min(cornerRadius.BottomLeft, maxR);

        if (brush != null && !TryFillPerCornerRoundedAsImageBrush(brush, x, y, width, height, tl, tr, br, bl))
        {
            var nativeBrush = GetNativeBrush(brush, x, y, width, height);
            if (nativeBrush != null)
            {
                _renderTarget.FillPerCornerRoundedRectangle(x, y, width, height, tl, tr, br, bl, nativeBrush);
            }
        }

        if (pen?.Brush != null)
        {
            if (pen.Brush is ImageBrush && TryDrawImageBrushStroke(pen,
                    new RectangleGeometry(rectangle, cornerRadius))) return;
            if (pen.DashStyle.Dashes.Count > 0)
            {
                DrawPathFigureNative(null, pen,
                    CssRoundedRectangleGeometry.Figure(rectangle,
                        new CssUsedBorderRadii(new Size(tl, tl), new Size(tr, tr),
                            new Size(br, br), new Size(bl, bl))),
                    FillRule.Nonzero, rectangle);
                return;
            }
            var strokeRight = SnapCoordinate(rectangle.X + rectangle.Width + Offset.X);
            var strokeBottom = SnapCoordinate(rectangle.Y + rectangle.Height + Offset.Y);
            var strokeW = strokeRight - x;
            var strokeH = strokeBottom - y;
            var strokeBrush = GetNativeStrokeBrush(pen, x, y, strokeW, strokeH);
            if (strokeBrush != null)
            {
                _renderTarget.DrawPerCornerRoundedRectangle(x, y, strokeW, strokeH, tl, tr, br, bl, strokeBrush, (float)pen.Thickness);
            }
        }
    }

    /// <inheritdoc />
    public override void DrawContentBorder(Brush? fillBrush, Pen? strokePen, Rect rectangle,
        double bottomLeftRadius, double bottomRightRadius)
    {
        if (_closed) return;

        // Always use managed BezierSegment path (native D2D arc direction is inverted)
        base.DrawContentBorder(fillBrush, strokePen, rectangle, bottomLeftRadius, bottomRightRadius);
    }

    /// <inheritdoc />
    public override void DrawLines(Pen pen, ReadOnlySpan<Point> endpoints)
    {
        if (_closed || pen?.Brush is null ||
            !double.IsFinite(pen.Thickness) || pen.Thickness <= 0 ||
            endpoints.Length < 2)
        {
            return;
        }

        bool dashed = pen.DashStyle.Dashes.Count > 0;
        if (dashed && pen.Brush is SolidColorBrush { CssImageLayout: null } solid)
        {
            DrawDashedLines(pen, solid, endpoints);
            return;
        }

        if (dashed || pen.Brush is ImageBrush or GradientBrush)
        {
            base.DrawLines(pen, endpoints);
            return;
        }

        // One brush-cache lookup for the whole solid batch, then a tight
        // loop of native DrawLine calls.
        var nativeBrush = GetNativeBrush(pen.Brush);
        if (nativeBrush is null)
        {
            return;
        }

        var thickness = (float)pen.Thickness;
        var pairs = endpoints.Length / 2;

        for (int i = 0; i < pairs; i++)
        {
            var p0 = endpoints[2 * i];
            var p1 = endpoints[2 * i + 1];
            var x0 = SnapCoordinate(p0.X + Offset.X);
            var y0 = SnapCoordinate(p0.Y + Offset.Y);
            var x1 = SnapCoordinate(p1.X + Offset.X);
            var y1 = SnapCoordinate(p1.Y + Offset.Y);

            _renderTarget.DrawLine(x0, y0, x1, y1, nativeBrush, thickness);
        }
    }

    private void DrawDashedLines(Pen pen, SolidColorBrush brush, ReadOnlySpan<Point> endpoints)
    {
        Span<float> scratch = stackalloc float[InlineDashCapacity];
        if (!TryCreateNativeDash(pen, scratch, out var dashes, out var dashOffset)) return;

        var nativeBrush = GetNativeBrush(brush);
        if (nativeBrush is null) return;

        var offset = Offset;
        var thickness = (float)pen.Thickness;
        var join = (int)pen.LineJoin;
        var miterLimit = (float)pen.MiterLimit;
        var cap = dashes.IsEmpty ? (int)pen.StartLineCap : GetNativeLineDashCap(pen.DashCap);
        Span<float> commands = stackalloc float[3];
        commands[0] = 0;

        // Stroke each line independently to preserve phase, caps and alpha at intersections.
        for (int i = 0; i + 1 < endpoints.Length; i += 2)
        {
            var start = endpoints[i];
            var end = endpoints[i + 1];
            commands[1] = SnapCoordinate(end.X + offset.X);
            commands[2] = SnapCoordinate(end.Y + offset.Y);
            _renderTarget.StrokePathSpan(SnapCoordinate(start.X + offset.X), SnapCoordinate(start.Y + offset.Y),
                commands, nativeBrush, thickness, closed: false, lineJoin: join, miterLimit: miterLimit,
                lineCap: cap, dashPattern: dashes, dashOffset: dashOffset);
        }
    }

    private static int GetNativeLineDashCap(PenLineCap cap) => cap switch
    {
        PenLineCap.Round => 2,
        PenLineCap.Square => 1,
        _ => 0,
    };

    /// <inheritdoc />
    public override void DrawPoints(Brush? brush, ReadOnlySpan<Point> centers, double radius)
    {
        if (_closed || brush is null || centers.IsEmpty || !(radius > 0))
        {
            return;
        }

        // Fast path: the native ellipse batch API already exists and packs
        // N solid-color circles into a single FillEllipseBatch call. Wrap
        // the per-point DrawEllipse loop in a Begin/End scope so each
        // DrawEllipse takes the existing batch-buffer fast path at line 498.
        //
        // The only contract the batch buffer requires is `brush is
        // SolidColorBrush && pen == null` — DrawPoints enforces both by
        // construction. Non-solid brushes fall through the base loop,
        // which still works (one native call per point) but misses the
        // packed path; documented as a caller responsibility.
        if (brush is SolidColorBrush)
        {
            var wasBatching = _isEllipseBatching;
            if (!wasBatching)
            {
                BeginEllipseBatch(centers.Length);
            }
            try
            {
                for (int i = 0; i < centers.Length; i++)
                {
                    DrawEllipse(brush, pen: null, centers[i], radius, radius);
                }
            }
            finally
            {
                if (!wasBatching)
                {
                    EndEllipseBatch();
                }
            }
            return;
        }

        // Non-solid fill: fall back to the default loop. Still correct,
        // just no batch packing.
        base.DrawPoints(brush, centers, radius);
    }

    /// <inheritdoc />
    public override void DrawEllipse(Brush? brush, Pen? pen, Point center, double radiusX, double radiusY)
    {
        if (_closed) return;
        if (brush is CssLayeredBackgroundBrush layers)
        {
            var bounds = new Rect(center.X - radiusX, center.Y - radiusY, radiusX * 2, radiusY * 2);
            DrawLayeredBackground(layers, bounds, (center, radiusX, radiusY),
                static (context, value, shape) => context.DrawEllipse(value, null, shape.center, shape.radiusX, shape.radiusY));
            if (pen is not null) DrawEllipse(null, pen, center, radiusX, radiusY);
            return;
        }

        // Pass center through SnapCoordinate so it follows the same rule as all
        // other shapes: snap only when the value already sits on a device-pixel
        // boundary, otherwise let the fractional float through for AA. The old
        // unconditional Math.Round here claimed to "prevent sub-pixel jittering"
        // but actually CAUSED it — spring animations sweeping continuous values
        // through .5 got collapsed to neighbouring integers each frame.
        var cx = SnapCoordinate(center.X + Offset.X);
        var cy = SnapCoordinate(center.Y + Offset.Y);
        var rx = (float)radiusX;
        var ry = (float)radiusY;

        // Fast path: batch filled ellipses with solid color brushes (particle brushes)
        if (_isEllipseBatching && brush is SolidColorBrush solidBrush && pen == null)
        {
            EnsureBatchCapacity();
            var offset = _ellipseBatchCount * 5;
            _ellipseBatchBuffer![offset] = cx;
            _ellipseBatchBuffer[offset + 1] = cy;
            _ellipseBatchBuffer[offset + 2] = rx;
            _ellipseBatchBuffer[offset + 3] = ry;
            // Pack color as RGBA uint32 stored in float bits
            var c = solidBrush.Color;
            uint packed = (uint)c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);
            _ellipseBatchBuffer[offset + 4] = BitConverter.Int32BitsToSingle((int)packed);
            _ellipseBatchCount++;
            return;
        }

        // Bounding box for gradient brush coordinate conversion
        float bx = cx - rx, by = cy - ry, bw = rx * 2, bh = ry * 2;

        // Fill
        if (brush != null && !TryFillEllipseAsImageBrush(brush, cx, cy, rx, ry))
        {
            var nativeBrush = GetNativeBrush(brush, bx, by, bw, bh);
            if (nativeBrush != null)
            {
                _renderTarget.FillEllipse(cx, cy, rx, ry, nativeBrush);
            }
        }

        // Stroke
        if (pen?.Brush != null)
        {
            if (pen.Brush is ImageBrush && TryDrawImageBrushStroke(pen,
                    new EllipseGeometry(center, radiusX, radiusY))) return;
            if (pen.DashStyle.Dashes.Count > 0 && radiusX > 0 && radiusY > 0)
            {
                DrawPathFigureNative(null, pen, CreateEllipseStrokeFigure(center, radiusX, radiusY),
                    FillRule.Nonzero, new Rect(center.X - radiusX, center.Y - radiusY,
                        radiusX * 2, radiusY * 2));
                return;
            }
            var strokeBrush = GetNativeStrokeBrush(pen, bx, by, bw, bh);
            if (strokeBrush != null)
            {
                _renderTarget.DrawEllipse(cx, cy, rx, ry, strokeBrush, (float)pen.Thickness);
            }
        }
    }

    private static PathFigure CreateEllipseStrokeFigure(Point center, double radiusX, double radiusY)
    {
        var figure = new PathFigure
        {
            StartPoint = new Point(center.X + radiusX, center.Y),
            IsClosed = true,
            IsFilled = false,
        };
        var radius = new Size(radiusX, radiusY);
        figure.Segments.Add(new ArcSegment(new Point(center.X, center.Y + radiusY),
            radius, 0, false, SweepDirection.Clockwise, true));
        figure.Segments.Add(new ArcSegment(new Point(center.X - radiusX, center.Y),
            radius, 0, false, SweepDirection.Clockwise, true));
        figure.Segments.Add(new ArcSegment(new Point(center.X, center.Y - radiusY),
            radius, 0, false, SweepDirection.Clockwise, true));
        figure.Segments.Add(new ArcSegment(new Point(center.X + radiusX, center.Y),
            radius, 0, false, SweepDirection.Clockwise, true));
        return figure;
    }

    private void EnsureBatchCapacity()
    {
        var needed = (_ellipseBatchCount + 1) * 5;
        if (_ellipseBatchBuffer == null || _ellipseBatchBuffer.Length < needed)
        {
            var newSize = Math.Max(needed, (_ellipseBatchBuffer?.Length ?? 256) * 2);
            var newBuffer = new float[newSize];
            if (_ellipseBatchBuffer != null)
                Array.Copy(_ellipseBatchBuffer, newBuffer, _ellipseBatchCount * 5);
            _ellipseBatchBuffer = newBuffer;
        }
    }

    /// <inheritdoc />
    public override void DrawText(FormattedText formattedText, Point origin)
    {
        if (_closed || formattedText is null) return;
        if (formattedText.GlyphVisibility == 0)
        {
            DrawTextCore(formattedText, origin);
            return;
        }
        _renderTarget.SetTextGlyphRanges(formattedText.GlyphRanges, formattedText.GlyphVisibility);
        try { DrawTextCore(formattedText, origin); }
        finally { _renderTarget.SetTextGlyphRanges(null, 0); }
    }

    private void DrawTextCore(FormattedText formattedText, Point origin)
    {
        if (!_closed && formattedText?.PlatformTextLine is NativeTextParagraph.Line line)
        {
            var x = (float)(origin.X + Offset.X); var y = (float)(origin.Y + Offset.Y);
            if (formattedText.Foreground is GradientBrush gradient)
            {
                // Paint the retained glyphs, preserving font spans, bidi and
                // source ownership. Visibility never changes the brush box.
                var bounds = line.BrushBounds;
                var brush = GetNativeBrush(gradient, x + (float)bounds.X, y + (float)bounds.Y,
                    (float)bounds.Width, (float)bounds.Height);
                if (brush is not null) _renderTarget.DrawParagraphLine(line, x, y, brush);
            }
            else _renderTarget.DrawParagraphLine(line, x, y);
            return;
        }
        if (_closed || formattedText == null || formattedText.FontSize == 0 || string.IsNullOrEmpty(formattedText.Text)) return;
        var renderingFamily = Jalium.UI.Styling.CssFontFaces.MaterializeSource(
            FontWidthRenderingSource.ForFormattedText(formattedText.FontFamily, formattedText.FontStretch), formattedText.Text);
        if (Jalium.UI.Styling.CssFontFaces.IsBlocked(renderingFamily)) return;
        Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.DRAW_TEXT2);

        var mx = origin.X + Offset.X;
        var my = origin.Y + Offset.Y;

        // Editor fragments can carry only approximate metrics because their
        // shaped advances were already supplied by the surrounding layout.
        // A gradient needs native glyph extents as well. Measure a private copy
        // so painting never changes a caller's or retained command's metrics.
        if (formattedText.Foreground is GradientBrush && !formattedText.IsMeasured)
        {
            var measured = formattedText.CreateRenderSnapshot(formattedText.Foreground);
            if (TextMeasurement.MeasureText(measured)) formattedText = measured;
        }

        // Gradient foregrounds are mapped onto the text's own box. The old call passed
        // no bounds at all (GetNativeBrush(brush) ⇒ a 0×0 rect), which degenerates a
        // RelativeToBoundingBox gradient — every stop collapses onto the same point, so
        // even a backend that CAN render gradient text has nothing meaningful to sample.
        // Measured extents, not MaxTextWidth/Height: those are the layout CONSTRAINT and
        // are routinely unbounded (the 10000 fallback below), which would stretch the
        // gradient across a box the text occupies a sliver of.
        var brushW = (float)formattedText.Width;
        var brushH = (float)formattedText.Height;
        if (brushW <= 0 || float.IsInfinity(brushW) || float.IsNaN(brushW)) brushW = 0;
        if (brushH <= 0 || float.IsInfinity(brushH) || float.IsNaN(brushH)) brushH = 0;

        // The brush is created per branch below, NOT here: the two call paths hand
        // native DIFFERENT coordinate spaces, and a RelativeToBoundingBox gradient is
        // resolved to absolute coordinates at creation time against the bounds given
        // here. Binding it once up front pins the gradient to the pre-transform box
        // while the scale-compensated branch reports glyph positions in screen space —
        // every glyph then samples the gradient at the wrong place (on a 150% display
        // the sampling coordinate is 1.5× the mapped one, so most glyphs clamp to the
        // last stop and the gradient looks frozen and truncated).
        // Solid brushes ignore the bounds entirely, so this costs the common path nothing.
        if (formattedText.Foreground == null) return;

        var width = (float)formattedText.MaxTextWidth;
        var height = (float)formattedText.MaxTextHeight;
        bool noWrap = OperatingSystem.IsMacOS() && (formattedText.NativeNoWrap || !float.IsFinite(width) || width <= 0);
        if (width <= 0 || float.IsInfinity(width) || float.IsNaN(width)) width = 10000;
        if (height <= 0 || float.IsInfinity(height) || float.IsNaN(height)) height = 10000;

        // When a non-translate transform is active, the native renderer applies
        // the transform on the CPU by (a) translating the text origin and
        // (b) scaling each glyph quad's size by the matrix's scale factor. Step
        // (b) stretches an atlas that was rasterized at the original font size,
        // producing a blurry result for any scale != 1. To fix this, we pre-
        // rasterize the glyph atlas at the screen-effective font size, push an
        // inverse matrix so the native matrix cancels out, and hand native the
        // screen-space coordinates — leaving it with an identity transform and
        // glyphs already at their final resolution.
        var nm11 = _currentNativeMatrix[0];
        var nm12 = _currentNativeMatrix[1];
        var nm21 = _currentNativeMatrix[2];
        var nm22 = _currentNativeMatrix[3];
        var ndx = _currentNativeMatrix[4];
        var ndy = _currentNativeMatrix[5];

        bool isIdentity = _nativeTransformDepth <= 0 ||
            (Math.Abs(nm11 - 1.0) < 1e-6 && Math.Abs(nm12) < 1e-6 &&
             Math.Abs(nm21) < 1e-6 && Math.Abs(nm22 - 1.0) < 1e-6 &&
             Math.Abs(ndx) < 1e-6 && Math.Abs(ndy) < 1e-6);


        // Pixel-snap the effective font size (mirrors WPF TextFormattingMode.Display) and
        // degrade heavy weights at sizes where CJK strokes collide (WinUI's gasp-table
        // hinting does the same implicitly). These passes apply to both identity-matrix
        // and scale-compensated paths: under identity the caller's font size is usually
        // already an integer so snapping is a no-op, but the weight degradation matters
        // for small-size bold that's blurry regardless of scale.
        var fontScale = 1.0;
        // D3D12 rasterizes transformed glyphs at the final device resolution.
        // Keep its original layout and pass the matrix through: recreating a
        // layout at the scaled font size rounds fallback baselines differently
        // from the surrounding geometry (a 1px jump during a 1.00 -> 1.03 zoom).
        // Animated text keeps the original layout and baseline while the native
        // matrix scales its glyphs. Recreating a layout at every fractional em
        // size changes fallback metrics and line-box rounding mid-animation.
        var preserveNativeScaleDeformation = _nativeTextTransformDepth > 0 ||
            formattedText.TextHintingMode == (int)TextHintingMode.Animated ||
            _renderTarget.Backend == RenderBackend.D3D12;
        if (!isIdentity)
        {
            var scaleX = Math.Sqrt(nm11 * nm11 + nm12 * nm12);
            var scaleY = Math.Sqrt(nm21 * nm21 + nm22 * nm22);
            if (scaleX <= 1e-6 || scaleY <= 1e-6) return; // degenerate

            // The screen-resolution compensation below intentionally flattens
            // the active matrix into one font size. That is right for a regular
            // uniform zoom, but it erases axis-aligned non-uniform deformation:
            // liquid-glass drag stretches the border on one axis and compresses
            // it on the other, so text must keep the native matrix just like the
            // other child content does.
            preserveNativeScaleDeformation |= ShouldPreserveNativeTextScaleDeformation(
                nm11, nm12, nm21, nm22, scaleX, scaleY);
            if (!preserveNativeScaleDeformation)
            {
                fontScale = Math.Max(scaleX, scaleY);
            }
        }

        var rawScaledFontSize = formattedText.FontSize * fontScale;
        // Pixel snapping is disabled: the em size is NOT rounded to a whole pixel,
        // so font-size animations scale smoothly. (Cost: fractional sizes create
        // more glyph-atlas entries; the native atlas absorbs this.)
        var effectiveFontSize = Math.Max(1.0, rawScaledFontSize);

        // Weight degradation threshold: 13px is the knee where YaHei Bold strokes
        // start merging on a 1:1 pixel grid. Below that, fall back to Medium/Regular
        // so small CJK labels stay readable instead of turning into dark blobs.
        var effectiveWeight = formattedText.FontWeight;
        if (effectiveFontSize < 13.0 && effectiveWeight >= 500)
        {
            effectiveWeight = 400;
        }

        if (isIdentity || preserveNativeScaleDeformation)
        {
            // Glyph placement policy follows TextOptions.TextFormattingMode, the
            // same split WPF makes:
            //   Ideal   (default) → sub-pixel positioning. The layout's advances are
            //             natural (fractional) DirectWrite metrics, so every glyph
            //             pen lands on a fraction; the native atlas keeps 1/8-px
            //             phases measured from the final screen pen and the run is
            //             drawn with the spacing the font designer intended.
            //   Display           → whole-pixel pen snapping (each glyph pen rounded
            //             to the nearest physical pixel, byte-identical bitmap for
            //             every instance of a character).
            // Display used to be the only behaviour. With natural advances it rounds
            // each pen INDEPENDENTLY, so two neighbouring gaps can be off by up to a
            // whole pixel in opposite directions: in a 14px bold label "Desktop" read
            // as "Desk to p" because the k→t gap rounded wide and s→k / t→o rounded
            // tight. A pixel is a large fraction of a bold letter gap, so the
            // inconsistency is obvious at small UI sizes — the exact case the
            // snapping was supposed to make look crisp. Sub-pixel placement keeps the
            // bitmaps point-sampled (no resampling blur); only where a glyph lands
            // changes, by at most 1/8 px from its true position.
            // JALIUM_TEXT_SUBPIXEL_POSITIONING=0 restores the snapped path for A/B.
            var identitySubpixel = !s_subpixelPositioningDisabled &&
                formattedText.TextFormattingMode == (int)TextFormattingMode.Ideal;
            var format = GetTextFormat(
                renderingFamily,
                effectiveFontSize,
                effectiveWeight,
                formattedText.FontStyle,
                formattedText.TextRenderingMode,
                formattedText.TextFormattingMode,
                formattedText.TextHintingMode,
                subpixelPositioning: identitySubpixel, noWrap: noWrap, textAlignment: formattedText.NativeTextAlignment ?? TextAlignment.Left, flowDirection: formattedText.FlowDirection, naturalDirection: formattedText.NaturalBidiDirection);
            if (format == null) return;

            var x = (float)mx;
            var y = (float)my; // pixel snapping disabled: the line-box top Y passes through unrounded
            // Native receives the untransformed origin here, so the gradient maps onto
            // the text box in that same space.
            var identityBrush = GetNativeBrush(formattedText.Foreground, x, y, brushW, brushH);
            if (identityBrush == null) return;
            _renderTarget.DrawText(formattedText.Text, format, x, y, width, height, identityBrush);
            return;
        }

        // Under a live scale the run's pens move continuously — every frame of a
        // 1.00→1.03 hover zoom re-lays the text out at a slightly different em
        // size, so each glyph's screen X drifts by a fraction of a pixel. With
        // whole-pixel pen snapping every glyph crosses its own pixel boundary at
        // a different instant and the characters visibly tremble left/right
        // against the smoothly scaling box. Sub-pixel positioning keeps 1/8-px
        // phases measured from the final screen pen instead, so the spacing
        // stays exact while the glyph bitmaps remain crisp. Unlike the identity
        // branch it is requested regardless of TextFormattingMode: a Display-mode
        // label that zooms still has to stay still while it zooms.
        var scaledFormat = GetTextFormat(
            renderingFamily,
            effectiveFontSize,
            effectiveWeight,
            formattedText.FontStyle,
            formattedText.TextRenderingMode,
            formattedText.TextFormattingMode,
            formattedText.TextHintingMode,
            subpixelPositioning: !s_subpixelPositioningDisabled, noWrap: noWrap, textAlignment: formattedText.NativeTextAlignment ?? TextAlignment.Left, flowDirection: formattedText.FlowDirection, naturalDirection: formattedText.NaturalBidiDirection);
        if (scaledFormat == null) return;

        // Screen-space origin = current matrix applied to (mx, my). The origin
        // is the text layout box's top-left (native backends place the first
        // baseline at y + ascent). Pixel snapping is disabled: Y is NOT rounded
        // so vertical text animation under a scale transform stays smooth.
        var screenX = (float)(nm11 * mx + nm21 * my + ndx);
        var screenY = (float)(nm12 * mx + nm22 * my + ndy);

        // Layout bounding box scales with the actual em size used, so wrap positions
        // stay consistent with the effective glyph metrics.
        var effectiveScale = effectiveFontSize / formattedText.FontSize;
        var scaledWidth = (float)(width * effectiveScale);
        var scaledHeight = (float)(height * effectiveScale);

        // Inverse of the current 2x2 linear part; affine inverse translation is
        // -A^{-1} * t. For a pure scale (m12=m21=0) this is simply the diagonal reciprocal.
        var det = nm11 * nm22 - nm12 * nm21;
        if (Math.Abs(det) < 1e-12) return;
        var invA11 = nm22 / det;
        var invA12 = -nm12 / det;
        var invA21 = -nm21 / det;
        var invA22 = nm11 / det;
        var invDx = -(invA11 * ndx + invA21 * ndy);
        var invDy = -(invA12 * ndx + invA22 * ndy);

        // Native's compose is new_top = old_top * incoming. We pick incoming so that
        // old_top * incoming = Identity, i.e. incoming = old_top^{-1}. After this
        // transient push, the native CPU-side transform does nothing, so the
        // screen-space coords below go directly onto the glyph atlas.
        //
        // The push + DrawText + pop is bundled into a single P/Invoke through
        // DrawTextWithInverseTransform so this fast-path costs one boundary
        // crossing instead of three — material at 800+ DrawText calls/frame.
        Span<float> inverse = stackalloc float[6]
        {
            (float)invA11, (float)invA12,
            (float)invA21, (float)invA22,
            (float)invDx,  (float)invDy
        };
        // Glyph positions below are SCREEN space (the inverse push cancels native's
        // transform), and the box is scaled by the effective em size — so the gradient
        // must be mapped onto that same screen-space box, not the pre-transform one.
        var screenBrush = GetNativeBrush(
            formattedText.Foreground,
            screenX, screenY,
            (float)(brushW * effectiveScale), (float)(brushH * effectiveScale));
        if (screenBrush == null) return;

        _renderTarget.DrawTextWithInverseTransform(
            formattedText.Text, scaledFormat,
            screenX, screenY, scaledWidth, scaledHeight, screenBrush,
            inverse);
    }

    private static bool ShouldPreserveNativeTextScaleDeformation(
        double m11,
        double m12,
        double m21,
        double m22,
        double scaleX,
        double scaleY)
    {
        const double axisAlignmentEpsilon = 1e-6;
        const double scaleDifferenceEpsilon = 0.001;

        // A positive font size cannot encode a reflection or a half turn.
        // Preserve the signed matrix, just as for rotation/skew, instead of
        // painting upright glyphs from the transformed box's opposite edge.
        if (m11 < 0 || m22 < 0) return true;

        // Rotation / skew: the screen-resolution compensation below can only
        // express the matrix as ONE font size, which is exactly what an angle
        // cannot be folded into — so it used to be dropped outright and a
        // rotated card rendered with upright glyphs. Keeping the live matrix
        // instead hands the rotation to the native glyph rasterizer, which bakes
        // it into the atlas bitmap (D3D12GlyphAtlas / VulkanGlyphAtlas take the
        // full 2x2 and rasterize THROUGH it).
        //
        // The threshold is scale-RELATIVE and matches the native side's own
        // axis-aligned test, so the two never disagree about which class a
        // transform belongs to: a matrix native treats as axis-aligned must not
        // be sent down this path, or the run would be laid out at 1x while
        // native still expects the compensated size.
        double scaleReference = Math.Max(Math.Max(scaleX, scaleY), 1.0);
        double rotationEpsilon = 1e-3 * scaleReference;
        if (Math.Abs(m12) > rotationEpsilon || Math.Abs(m21) > rotationEpsilon)
        {
            return true;
        }

        return Math.Abs(m12) <= axisAlignmentEpsilon &&
               Math.Abs(m21) <= axisAlignmentEpsilon &&
               Math.Abs(scaleX - scaleY) > scaleDifferenceEpsilon;
    }

    internal void PushNativeTextTransform()
    {
        _nativeTextTransformDepth++;
    }

    internal void PopNativeTextTransform()
    {
        if (_nativeTextTransformDepth > 0)
        {
            _nativeTextTransformDepth--;
        }
    }

    /// <inheritdoc />
    public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry)
        => DrawGeometry(brush, pen, geometry, EdgeMode.Unspecified);

    private int _pathEdgeMode = -1;

    public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry, EdgeMode edgeMode)
    {
        if (_closed || geometry == null) return;
        if (_renderTarget.Backend == RenderBackend.Software && pen is { SvgViewportStroke: true })
        {
            if (brush is not null) DrawGeometry(brush, null, geometry, edgeMode);
            var stroke = new GeometryDrawing(null, pen, geometry);
            var bounds = stroke.Bounds;
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 ||
                !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
                !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)) return;
            GetTransformScale(out var sx, out var sy);
            sx = Math.Max(1, sx * _renderTarget.DpiScaleX);
            sy = Math.Max(1, sy * _renderTarget.DpiScaleY);
            if (!double.IsFinite(sx) || !double.IsFinite(sy)) return;
            var left = Math.Floor(bounds.Left * sx); var top = Math.Floor(bounds.Top * sy);
            var right = Math.Ceiling(bounds.Right * sx); var bottom = Math.Ceiling(bounds.Bottom * sy);
            var width = (int)Math.Clamp(right - left, 1, 4096);
            var height = (int)Math.Clamp(bottom - top, 1, 4096);
            // Retain integer raster extents: dividing by a non-exact scale
            // and multiplying again can otherwise ceil an extra pixel.
            bounds = new(left / sx, top / sy, (right - left) / sx, (bottom - top) / sy);
            if (SoftwareVectorRasterizer.Rasterize(stroke, width, height, bounds) is { } pixels)
            {
                // Use the existing frame-aware image cache for native resource
                // lifetime and budget management, including grouped captures.
                var bitmap = BitmapSource.Create(width, height, 96 * width / bounds.Width,
                    96 * height / bounds.Height, PixelFormats.Bgra32, null, pixels, width * 4);
                DrawImage(bitmap, bounds, BitmapScalingMode.NearestNeighbor);
            }
            return;
        }
        if (brush is CssLayeredBackgroundBrush layers)
        {
            DrawLayeredBackground(layers, geometry.Bounds, (geometry, edgeMode),
                static (context, value, shape) => context.DrawGeometry(value, null, shape.geometry, shape.edgeMode));
            if (pen is not null) DrawGeometry(null, pen, geometry, edgeMode);
            return;
        }
        Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.DRAW_GEO);

        if (_svgDiagActive)
            _svgDrawGeometryCount++;

        // Apply Geometry.Transform if set
        var geometryTransform = geometry.Transform;
        bool pushedTransform = false;
        if (geometryTransform != null && !geometryTransform.Value.IsIdentity)
        {
            PushTransform(geometryTransform);
            pushedTransform = true;
        }

        var previousEdgeMode = _pathEdgeMode;
        if (edgeMode != EdgeMode.Unspecified) _pathEdgeMode = (int)edgeMode;
        try
        {
            DrawGeometryCore(brush, pen, geometry);
        }
        finally
        {
            _pathEdgeMode = previousEdgeMode;
            if (pushedTransform)
                Pop();
        }
    }

    private void DrawGeometryCore(Brush? brush, Pen? pen, Geometry geometry)
    {
        if (geometry is Jalium.UI.Styling.CssRoundedRectangleGeometry cssRounded)
        {
            if (_renderTarget.Backend == RenderBackend.Metal && brush is not null &&
                brush is not ImageBrush && _pathEdgeMode != 1 &&
                TryFillCssRoundedRectangle(brush, cssRounded))
            {
                if (pen is not null) DrawPathGeometry(null, pen, cssRounded.Path);
            }
            else if (_renderTarget.Backend == RenderBackend.Metal)
                DrawPathGeometry(brush, pen, cssRounded.Path);
            else if (brush is ImageBrush imageBrush)
            {
                var bounds = new Rect(cssRounded.Rect.X + Offset.X, cssRounded.Rect.Y + Offset.Y, cssRounded.Rect.Width, cssRounded.Rect.Height);
                var contour = new NativeEllipticalClip(bounds, cssRounded.Radii, ClipEdges.All);
                FillImageBrushTiles(imageBrush, bounds, ImageBrushClipKind.Rect,
                    (float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height, 0, 0, contour);
                if (pen is not null) DrawPathGeometry(null, pen, cssRounded.Path);
            }
            else DrawPathGeometry(brush, pen, cssRounded.Path);
            return;
        }
        // Geometry drawing uses the same EdgeMode, brush and full pen contract
        // as PathGeometry. Shape-specific native entry points omit that metadata.
        if (_renderTarget.Backend == RenderBackend.Metal)
        {
            var primitivePath = geometry switch
            {
                RectangleGeometry rectangle => rectangle.GetPathGeometry(),
                EllipseGeometry ellipse => ellipse.GetPathGeometry(),
                LineGeometry line => line.GetFlattenedPathGeometry(),
                _ => null,
            };
            if (primitivePath is not null)
            {
                DrawPathGeometry(brush, pen, primitivePath);
                return;
            }
        }
        // Handle geometry types
        if (geometry is RectangleGeometry rectGeom)
        {
            if (rectGeom.HasPerCornerRadii || rectGeom.RadiusX < 0 || rectGeom.RadiusY < 0 ||
                rectGeom.Rect.Width <= 0 || rectGeom.Rect.Height <= 0)
            {
                DrawPathGeometry(brush, pen, rectGeom.GetPathGeometry());
            }
            else if (rectGeom.RadiusX > 0 || rectGeom.RadiusY > 0)
            {
                DrawRoundedRectangle(brush, pen, rectGeom.Rect, rectGeom.RadiusX, rectGeom.RadiusY);
            }
            else
            {
                DrawRectangle(brush, pen, rectGeom.Rect);
            }
        }
        else if (geometry is EllipseGeometry ellipseGeom)
        {
            if (ellipseGeom.RadiusX == 0 || ellipseGeom.RadiusY == 0 ||
                !double.IsFinite(ellipseGeom.RadiusX) || !double.IsFinite(ellipseGeom.RadiusY))
                DrawPathGeometry(brush, pen, ellipseGeom.GetPathGeometry());
            else
                DrawEllipse(brush, pen, ellipseGeom.Center, Math.Abs(ellipseGeom.RadiusX), Math.Abs(ellipseGeom.RadiusY));
        }
        else if (geometry is LineGeometry lineGeom)
        {
            if (pen != null)
            {
                DrawLine(pen, lineGeom.StartPoint, lineGeom.EndPoint);
            }
        }
        else if (geometry is GeometryGroup group)
        {
            DrawPathGeometry(brush, pen, FlattenGeometryGroup(group, DevicePathTolerance()));
        }
        else if (geometry is CombinedGeometry combined)
        {
            // Route through the real boolean combiner (Geometry.Combine via
            // GetFlattenedPathGeometry) so the GPU path matches the software backend
            // instead of the old per-mode bounding-box approximations. The flattened
            // result carries FillRule.Nonzero and is filled by the standard path pipeline.
            var flat = _renderTarget.Backend == RenderBackend.Metal
                ? combined.GetFlattenedPathGeometry(DevicePathTolerance(), ToleranceType.Absolute)
                : combined.GetFlattenedPathGeometry();
            if (!flat.IsEmpty())
                DrawPathGeometry(brush, pen, flat);
        }
        else if (geometry is StreamGeometry streamGeom)
        {
            var inner = streamGeom.GetPathGeometry();
            if (inner != null)
                DrawPathGeometry(brush, pen, inner);
        }
        else if (geometry is PathGeometry pathGeom)
        {
            DrawPathGeometry(brush, pen, pathGeom);
        }
    }

    private bool TryFillCssRoundedRectangle(Brush brush, CssRoundedRectangleGeometry geometry)
    {
        // Circular CSS corners can use the existing GPU primitive. Routing a
        // moving card background through FillPath would scan its entire area
        // again for every new fractional scroll position. Keep elliptical,
        // oversized and explicitly aliased corners on the general path route.
        var rect = geometry.Rect;
        var radii = geometry.Radii;
        double limit = Math.Min(rect.Width, rect.Height) / 2;
        bool Circular(Size radius) => radius.Width == radius.Height &&
            radius.Width >= 0 && radius.Width <= limit;
        if (!(rect.Width > 0 && rect.Height > 0) ||
            !Circular(radii.TopLeft) || !Circular(radii.TopRight) ||
            !Circular(radii.BottomRight) || !Circular(radii.BottomLeft)) return false;
        float x = (float)(rect.X + Offset.X), y = (float)(rect.Y + Offset.Y);
        var nativeBrush = GetNativeBrush(brush, x, y, (float)rect.Width, (float)rect.Height);
        if (nativeBrush is null) return false;
        _renderTarget.FillPerCornerRoundedRectangle(x, y, (float)rect.Width, (float)rect.Height,
            (float)radii.TopLeft.Width, (float)radii.TopRight.Width,
            (float)radii.BottomRight.Width, (float)radii.BottomLeft.Width, nativeBrush);
        return true;
    }

    private static bool FigureHasCurves(PathFigure figure)
    {
        foreach (var segment in figure.Segments)
        {
            if (segment is BezierSegment or QuadraticBezierSegment
                or PolyBezierSegment or PolyQuadraticBezierSegment
                or ArcSegment)
            {
                return true;
            }
        }
        return false;
    }

    internal static PathGeometry FlattenGeometryGroup(GeometryGroup group, double tolerance = 0.125)
        => group.GetFlattenedPathGeometry(tolerance, ToleranceType.Absolute);

    private double DevicePathTolerance()
    {
        var m = _currentNativeMatrix;
        double xx = _renderTarget.DpiScaleX, yy = _renderTarget.DpiScaleY;
        double scale = _nativeTransformDepth > 0
            ? Math.Sqrt(Math.Pow(m[0]*xx,2)+Math.Pow(m[1]*yy,2)+
                Math.Pow(m[2]*xx,2)+Math.Pow(m[3]*yy,2))
            : Math.Max(xx,yy);
        return 0.125 / Math.Max(double.IsFinite(scale) ? scale : 1, 0.01);
    }

    private void DrawPathGeometry(Brush? brush, Pen? pen, PathGeometry pathGeom)
    {
        if (brush is ImageBrush imageBrush)
        {
            DrawMaskedImageBrush(imageBrush, pathGeom);
            if (pen is null) return;
            brush = null;
        }
        // Check if we need managed dashed stroke rendering
        bool hasDash = pen?.DashStyle?.Dashes is { Count: > 0 };
        // Native StrokePath handles caps and joins for every dashed figure.
        // The solid straight-line polygon route still appends round endpoint
        // caps below because native DrawPolygon has only butt caps.
        bool hasNonFlatCaps = pen != null && (
            pen.StartLineCap != PenLineCap.Flat ||
            pen.EndLineCap != PenLineCap.Flat);

        // 纯色描边不需要边界或填充轮廓，跳过临时几何的缓存分析。
        long boundsTickStart = _svgDiagActive ? Stopwatch.GetTimestamp() : 0;
        bool needsBrushBounds = NeedsGeometryBounds(brush) || NeedsGeometryBounds(pen?.Brush);
        var frozenInfo = pathGeom.IsFrozen && (brush is not null || needsBrushBounds)
            ? s_frozenPathGeometryInfo.GetValue(
                pathGeom,
                static geometry => new FrozenPathGeometryInfo(geometry))
            : null;
        var geoBounds = needsBrushBounds ? frozenInfo?.Bounds ?? pathGeom.Bounds : default;
        if (_svgDiagActive)
            _svgBoundsCalcTicks += Stopwatch.GetTimestamp() - boundsTickStart;

        // For fill: use compound path rendering when there are multiple figures
        // (enables proper hole/fill rule handling in the native triangulator)
        IReadOnlyList<PathFigure>? fillFigures = null;
        if (brush != null)
        {
            if (frozenInfo is not null)
            {
                fillFigures = frozenInfo.FillFigures;
            }
            else
            {
                _fillFigureBuffer ??= new List<PathFigure>();
                _fillFigureBuffer.Clear();
                foreach (var figure in pathGeom.Figures)
                {
                    if (figure.IsFilled)
                        _fillFigureBuffer.Add(figure);
                }

                fillFigures = _fillFigureBuffer;
            }
        }

        if (fillFigures is { Count: > 0 })
            DrawCompoundPathFill(brush!, fillFigures, pathGeom.FillRule, geoBounds);

        // Keep native stroke metadata and union coverage for open paths too.
        // The polygon route cannot express per-segment gaps or smooth joins.
        if (pen?.Brush != null)
        {
            if (TryDrawImageBrushStroke(pen, pathGeom)) return;
            if (_renderTarget.Backend != RenderBackend.Metal &&
                (pen.StartLineCap != pen.EndLineCap || pen.StartLineCap == PenLineCap.Triangle ||
                 pen.DashCap == PenLineCap.Triangle ||
                 pathGeom.Figures.Any(figure => figure.Segments.Any(segment => !segment.IsStroked || segment.IsSmoothJoin))))
            {
                // Backends using the polygon stroke route cannot preserve these
                // per-segment flags and asymmetric caps. Fill the actual stroke
                // region while retaining the original stroke paint coordinates.
                var outline = pathGeom.GetWidenedPathGeometry(pen, DevicePathTolerance(), ToleranceType.Absolute);
                if (outline.Figures.Count > 0)
                    DrawCompoundPathFill(pen.Brush, outline.Figures.ToArray(), FillRule.Nonzero, geoBounds, pen);
                return;
            }
            if (_renderTarget.Backend is RenderBackend.Metal or RenderBackend.Software)
            {
                DrawCompoundPathStroke(pen, pathGeom, geoBounds);
                return;
            }
            foreach (var figure in pathGeom.Figures)
            {
                // Whether the route taken below already renders the pen's line caps.
                // Native StrokePath does (ExpandStrokePath emits round/square caps from
                // the lineCap argument); native DrawPolygon hard-codes butt caps, and the
                // managed dash expansion strokes bare segments — those two need the
                // endpoint cap circles appended manually below. Appending them after
                // StrokePath too would double-paint the cap, which darkens visibly the
                // moment the stroke brush is translucent.
                bool routeRendersCaps;
                double capSnapDx = 0, capSnapDy = 0;
                if (hasDash || FigureHasCurves(figure) || pen.Brush is GradientBrush)
                {
                    // The shared native traversal keeps dash phase continuous
                    // around corners and across the closure seam.
                    DrawPathFigureNative(null, pen, figure, pathGeom.FillRule, geoBounds);
                    routeRendersCaps = true;
                }
                else
                {
                    // The polygon route may snap the stroke onto the crisp device
                    // phase; the manually appended cap circles below must follow
                    // the same translation or they sit up to half a pixel off the
                    // stroke they terminate.
                    DrawPathFigurePolygon(null, pen, figure, pathGeom.FillRule, geoBounds,
                        out capSnapDx, out capSnapDy);
                    routeRendersCaps = false;
                }

                // Endpoint cap circles for the routes that cannot render caps natively.
                if (!routeRendersCaps && hasNonFlatCaps && !figure.IsClosed && pen.Brush != null)
                {
                    var capRadius = pen.Thickness / 2;
                    var startPt = figure.StartPoint;
                    var endPt = startPt;
                    // Find the last point in the figure
                    foreach (var seg in figure.Segments)
                    {
                        if (seg is LineSegment ls) endPt = ls.Point;
                        else if (seg is PolyLineSegment pls && pls.Points.Count > 0) endPt = pls.Points[^1];
                        else if (seg is BezierSegment bs) endPt = bs.Point3;
                        else if (seg is PolyBezierSegment pbs && pbs.Points.Count > 0) endPt = pbs.Points[^1];
                        else if (seg is QuadraticBezierSegment qs) endPt = qs.Point2;
                        else if (seg is ArcSegment arcs) endPt = arcs.Point;
                    }
                    if (pen.StartLineCap == PenLineCap.Round)
                        DrawEllipse(pen.Brush, null,
                            new Point(startPt.X + capSnapDx, startPt.Y + capSnapDy), capRadius, capRadius);
                    if (pen.EndLineCap == PenLineCap.Round)
                        DrawEllipse(pen.Brush, null,
                            new Point(endPt.X + capSnapDx, endPt.Y + capSnapDy), capRadius, capRadius);
                }
            }
        }
    }

    private static bool NeedsGeometryBounds(Brush? brush)
        => brush is not null && (brush is not SolidColorBrush || brush.CssGradientLayout is not null);

    /// <summary>
    /// Sends multiple path figures as a single compound path to native FillPath,
    /// using tag 2 (MoveTo) to separate contours.  This enables the native
    /// triangulator to handle holes and fill rules correctly.
    /// </summary>
    private List<PathFigure>? _fillFigureBuffer;

    private void DrawCompoundPathFill(
        Brush brush,
        IReadOnlyList<PathFigure> figures,
        FillRule fillRule,
        Rect geoBounds,
        Pen? strokePen = null)
    {
        if (_svgDiagActive)
            _svgDrawCompoundCount++;

        _pathCommandBuffer ??= new List<float>(256);
        _pathCommandBuffer.Clear();
        var cmds = _pathCommandBuffer;
        var ox = Offset.X;
        var oy = Offset.Y;

        // First figure: use the normal startX/startY
        var firstFigure = figures[0];
        float startX = (float)(firstFigure.StartPoint.X + ox);
        float startY = (float)(firstFigure.StartPoint.Y + oy);

        AppendFigureSegments(cmds, firstFigure, firstFigure.StartPoint, ox, oy, nativeArcs: _renderTarget.Backend == RenderBackend.Metal);
        if (firstFigure.IsClosed) cmds.Add(5f); // ClosePath tag

        // Subsequent figures: use MoveTo (tag 2) to start new contours
        for (int f = 1; f < figures.Count; f++)
        {
            var figure = figures[f];
            cmds.Add(2f); // MoveTo tag
            cmds.Add((float)(figure.StartPoint.X + ox));
            cmds.Add((float)(figure.StartPoint.Y + oy));

            AppendFigureSegments(cmds, figure, figure.StartPoint, ox, oy, nativeArcs: _renderTarget.Backend == RenderBackend.Metal);
            if (figure.IsClosed) cmds.Add(5f); // ClosePath tag
        }

        if (cmds.Count == 0) return;

        var screenBounds = new Rect(geoBounds.X + ox, geoBounds.Y + oy, geoBounds.Width, geoBounds.Height);
        var nativeBrush = strokePen is null
            ? GetNativeBrush(brush, (float)screenBounds.X, (float)screenBounds.Y,
                (float)screenBounds.Width, (float)screenBounds.Height)
            : GetNativeStrokeBrush(strokePen, (float)screenBounds.X, (float)screenBounds.Y,
                (float)screenBounds.Width, (float)screenBounds.Height);
        if (nativeBrush != null)
        {
            int rule = fillRule == FillRule.Nonzero ? 1 : 0;
            var commandArray = CopyPathCommands(cmds);
            _renderTarget.FillPath(startX, startY, commandArray, cmds.Count, nativeBrush, rule, _pathEdgeMode);
        }
    }

    private List<float> BuildCompoundStrokeCommands(Pen pen, PathGeometry geometry, double? tolerance = null)
    {
        _pathCommandBuffer ??= new List<float>(256);
        var commands = _pathCommandBuffer;
        commands.Clear();
        foreach (var figure in geometry.Figures)
        {
            // Preserve fractional placement just like the other native primitives.
            // Snapping a straight figure's origin to the stroke phase also cancels
            // fractional offsets/translations on every animation frame.
            var ox = Offset.X; var oy = Offset.Y;
            commands.Add(2f); commands.Add((float)(figure.StartPoint.X + ox)); commands.Add((float)(figure.StartPoint.Y + oy));
            commands.Add(7f); commands.Add((int)pen.StartLineCap); commands.Add((int)pen.EndLineCap); commands.Add((int)pen.DashCap);
            if (tolerance is double absoluteTolerance)
                AppendFlattenedStrokeSegments(commands, figure, absoluteTolerance, ox, oy);
            else
                AppendFigureSegments(commands, figure, figure.StartPoint, ox, oy, strokeMetadata: true, nativeArcs: true);
            if (figure.IsClosed) commands.Add(5f);
        }
        return commands;
    }

    private void DrawCompoundPathStroke(Pen pen, PathGeometry geometry, Rect bounds)
    {
        Span<float> scratch = stackalloc float[InlineDashCapacity];
        if (!double.IsFinite(pen.Thickness) || pen.Thickness <= 0 ||
            !TryCreateNativeDash(pen, scratch, out var dashes, out var phase)) return;
        double? tolerance = pen.DashStyle.Dashes.Count > 0 && geometry.Figures.Any(FigureHasCurves)
            ? Math.Min(.0001, DevicePathTolerance() / 1600)
            : null;
        var commands = BuildCompoundStrokeCommands(pen, geometry, tolerance);
        if (commands.Count == 0) return;
        var brush = GetNativeStrokeBrush(pen, (float)(bounds.X + Offset.X), (float)(bounds.Y + Offset.Y),
            (float)bounds.Width, (float)bounds.Height);
        if (brush == null) return;
        _renderTarget.StrokePathSpan(0, 0, CopyPathCommands(commands).AsSpan(0, commands.Count), brush,
            (float)pen.Thickness, false, (int)pen.LineJoin, (float)pen.MiterLimit,
            (int)pen.DashCap, dashes, phase, _pathEdgeMode);
    }

    private void DrawWidenedStroke(Pen pen, PathFigure figure, FillRule fillRule)
    {
        // Build a single-figure PathGeometry, widen it, then fill the result
        var singleGeom = new PathGeometry { FillRule = fillRule };
        singleGeom.Figures.Add(figure);

        var widened = singleGeom.GetWidenedPathGeometry(pen);
        if (widened.Figures.Count == 0) return;

        var wBounds = widened.Bounds;
        var strokeBrush = pen.Brush;
        foreach (var wFigure in widened.Figures)
        {
            DrawPathFigurePolygon(strokeBrush, null, wFigure, FillRule.Nonzero, wBounds);
        }
    }

    /// <summary>
    /// Promotes a quadratic bezier to cubic and appends the cubic command.
    /// cp1 = start + 2/3*(ctrl - start), cp2 = end + 2/3*(ctrl - end)
    /// </summary>
    private static void AppendQuadAsCubic(List<float> cmds, Point start, Point ctrl, Point end, double ox, double oy)
    {
        var cp1X = start.X + 2.0 / 3.0 * (ctrl.X - start.X);
        var cp1Y = start.Y + 2.0 / 3.0 * (ctrl.Y - start.Y);
        var cp2X = end.X + 2.0 / 3.0 * (ctrl.X - end.X);
        var cp2Y = end.Y + 2.0 / 3.0 * (ctrl.Y - end.Y);

        cmds.Add(1f);
        cmds.Add((float)(cp1X + ox));
        cmds.Add((float)(cp1Y + oy));
        cmds.Add((float)(cp2X + ox));
        cmds.Add((float)(cp2Y + oy));
        cmds.Add((float)(end.X + ox));
        cmds.Add((float)(end.Y + oy));
    }

    /// <summary>
    /// Converts an SVG-style arc to cubic bezier curves appended to the command buffer.
    /// Uses the standard endpoint-to-center parameterization, then approximates each
    /// arc segment (≤ π/2) with a single cubic bezier.
    /// </summary>
    private static void AppendArcAsCubicBeziers(List<float> cmds, Point start, ArcSegment arc, double ox, double oy)
    {
        var end = arc.Point;
        var rx = arc.Size.Width;
        var ry = arc.Size.Height;

        // SVG omits coincident-endpoint arcs; zero radii become straight lines.
        if (start == end) return;
        if (rx == 0 || ry == 0)
        {
            cmds.Add(0f);
            cmds.Add((float)(end.X + ox));
            cmds.Add((float)(end.Y + oy));
            return;
        }

        // Convert endpoint parameterization to center parameterization (SVG spec F.6.5-F.6.6)
        var rotAngle = arc.RotationAngle * Math.PI / 180.0;
        var cosA = Math.Cos(rotAngle);
        var sinA = Math.Sin(rotAngle);

        var dx2 = (start.X - end.X) / 2.0;
        var dy2 = (start.Y - end.Y) / 2.0;
        var x1p = cosA * dx2 + sinA * dy2;
        var y1p = -sinA * dx2 + cosA * dy2;

        // Ensure radii are large enough
        var x1pSq = x1p * x1p;
        var y1pSq = y1p * y1p;
        var rxSq = rx * rx;
        var rySq = ry * ry;
        var lambda = x1pSq / rxSq + y1pSq / rySq;
        if (lambda > 1)
        {
            var sqrtLam = Math.Sqrt(lambda);
            rx *= sqrtLam;
            ry *= sqrtLam;
            rxSq = rx * rx;
            rySq = ry * ry;
        }

        // Calculate center point
        var sign = (arc.IsLargeArc != (arc.SweepDirection == SweepDirection.Clockwise)) ? 1.0 : -1.0;
        var sq = Math.Max(0, (rxSq * rySq - rxSq * y1pSq - rySq * x1pSq) / (rxSq * y1pSq + rySq * x1pSq));
        var coef = sign * Math.Sqrt(sq);
        var cxp = coef * rx * y1p / ry;
        var cyp = -coef * ry * x1p / rx;
        var cx = cosA * cxp - sinA * cyp + (start.X + end.X) / 2.0;
        var cy = sinA * cxp + cosA * cyp + (start.Y + end.Y) / 2.0;

        // Calculate start and sweep angles
        var startAngle = Math.Atan2((y1p - cyp) / ry, (x1p - cxp) / rx);
        var endAngle = Math.Atan2((-y1p - cyp) / ry, (-x1p - cxp) / rx);
        var deltaAngle = endAngle - startAngle;

        if (arc.SweepDirection == SweepDirection.Clockwise && deltaAngle < 0)
            deltaAngle += 2 * Math.PI;
        else if (arc.SweepDirection == SweepDirection.Counterclockwise && deltaAngle > 0)
            deltaAngle -= 2 * Math.PI;

        // Split into segments of at most π/2 and approximate each with a cubic bezier
        int segCount = (int)Math.Ceiling(Math.Abs(deltaAngle) / (Math.PI / 2.0));
        segCount = Math.Max(1, segCount);
        var segAngle = deltaAngle / segCount;

        for (int i = 0; i < segCount; i++)
        {
            var a1 = startAngle + segAngle * i;
            var a2 = a1 + segAngle;

            // Cubic bezier approximation of a unit circle arc from a1 to a2:
            // alpha = sin(da) * (sqrt(4 + 3*tan(da/2)^2) - 1) / 3
            var da = a2 - a1;
            var halfTan = Math.Tan(da / 2.0);
            var alpha = Math.Sin(da) * (Math.Sqrt(4 + 3 * halfTan * halfTan) - 1) / 3.0;

            var cos1 = Math.Cos(a1);
            var sin1 = Math.Sin(a1);
            var cos2 = Math.Cos(a2);
            var sin2 = Math.Sin(a2);

            // Points on the unit ellipse (before rotation/translation)
            var ep1x = rx * cos1;
            var ep1y = ry * sin1;
            var ep2x = rx * cos2;
            var ep2y = ry * sin2;

            // Control point tangent directions
            var d1x = -rx * sin1;
            var d1y = ry * cos1;
            var d2x = -rx * sin2;
            var d2y = ry * cos2;

            var cp1x = ep1x + alpha * d1x;
            var cp1y = ep1y + alpha * d1y;
            var cp2x = ep2x - alpha * d2x;
            var cp2y = ep2y - alpha * d2y;

            // Apply rotation and translation
            var fcp1x = cosA * cp1x - sinA * cp1y + cx;
            var fcp1y = sinA * cp1x + cosA * cp1y + cy;
            var fcp2x = cosA * cp2x - sinA * cp2y + cx;
            var fcp2y = sinA * cp2x + cosA * cp2y + cy;
            var fep2x = cosA * ep2x - sinA * ep2y + cx;
            var fep2y = sinA * ep2x + cosA * ep2y + cy;

            cmds.Add(1f); // BezierTo
            cmds.Add((float)(fcp1x + ox));
            cmds.Add((float)(fcp1y + oy));
            cmds.Add((float)(fcp2x + ox));
            cmds.Add((float)(fcp2y + oy));
            cmds.Add((float)(fep2x + ox));
            cmds.Add((float)(fep2y + oy));
        }
    }

    /// <summary>
    /// Appends all segments of a PathFigure to the command buffer.
    /// Used by both single-figure and compound-path rendering.
    /// </summary>
    private static Point AppendFigureSegments(List<float> cmds, PathFigure figure, Point currentPoint, double ox, double oy,
        bool strokeMetadata = false, bool nativeArcs = false)
    {
        foreach (var segment in figure.Segments)
        {
            void Flags()
            {
                if (!strokeMetadata) return;
                cmds.Add(6f);
                cmds.Add((segment.IsStroked ? 1 : 0) | (segment.IsSmoothJoin ? 2 : 0));
            }
            if (segment is LineSegment lineSeg)
            {
                Flags();
                cmds.Add(0f);
                cmds.Add((float)(lineSeg.Point.X + ox));
                cmds.Add((float)(lineSeg.Point.Y + oy));
                currentPoint = lineSeg.Point;
            }
            else if (segment is PolyLineSegment polyLine)
            {
                foreach (var pt in polyLine.Points)
                {
                    Flags();
                    cmds.Add(0f);
                    cmds.Add((float)(pt.X + ox));
                    cmds.Add((float)(pt.Y + oy));
                    currentPoint = pt;
                }
            }
            else if (segment is BezierSegment bezier)
            {
                Flags();
                cmds.Add(1f);
                cmds.Add((float)(bezier.Point1.X + ox));
                cmds.Add((float)(bezier.Point1.Y + oy));
                cmds.Add((float)(bezier.Point2.X + ox));
                cmds.Add((float)(bezier.Point2.Y + oy));
                cmds.Add((float)(bezier.Point3.X + ox));
                cmds.Add((float)(bezier.Point3.Y + oy));
                currentPoint = bezier.Point3;
            }
            else if (segment is PolyBezierSegment polyBezier)
            {
                var pts = polyBezier.Points;
                for (int i = 0; i + 2 < pts.Count; i += 3)
                {
                    Flags();
                    cmds.Add(1f);
                    cmds.Add((float)(pts[i].X + ox));
                    cmds.Add((float)(pts[i].Y + oy));
                    cmds.Add((float)(pts[i + 1].X + ox));
                    cmds.Add((float)(pts[i + 1].Y + oy));
                    cmds.Add((float)(pts[i + 2].X + ox));
                    cmds.Add((float)(pts[i + 2].Y + oy));
                    currentPoint = pts[i + 2];
                }
            }
            else if (segment is QuadraticBezierSegment quad)
            {
                // Native QuadTo tag 3: [3, cpx, cpy, ex, ey]
                Flags();
                cmds.Add(3f);
                cmds.Add((float)(quad.Point1.X + ox));
                cmds.Add((float)(quad.Point1.Y + oy));
                cmds.Add((float)(quad.Point2.X + ox));
                cmds.Add((float)(quad.Point2.Y + oy));
                currentPoint = quad.Point2;
            }
            else if (segment is PolyQuadraticBezierSegment polyQuad)
            {
                var pts = polyQuad.Points;
                for (int i = 0; i + 1 < pts.Count; i += 2)
                {
                    // Native QuadTo tag 3: [3, cpx, cpy, ex, ey]
                    Flags();
                    cmds.Add(3f);
                    cmds.Add((float)(pts[i].X + ox));
                    cmds.Add((float)(pts[i].Y + oy));
                    cmds.Add((float)(pts[i + 1].X + ox));
                    cmds.Add((float)(pts[i + 1].Y + oy));
                    currentPoint = pts[i + 1];
                }
            }
            else if (segment is ArcSegment arc)
            {
                // Metal preserves endpoint arcs; older backends use cubics.
                Flags();
                if (nativeArcs)
                {
                    cmds.Add(4f);
                    cmds.Add((float)(arc.Point.X + ox)); cmds.Add((float)(arc.Point.Y + oy));
                    cmds.Add((float)arc.Size.Width); cmds.Add((float)arc.Size.Height);
                    cmds.Add((float)arc.RotationAngle); cmds.Add(arc.IsLargeArc ? 1 : 0);
                    cmds.Add(arc.SweepDirection == SweepDirection.Clockwise ? 1 : 0);
                }
                else AppendArcAsCubicBeziers(cmds, currentPoint, arc, ox, oy);
                currentPoint = arc.Point;
            }
        }
        return currentPoint;
    }

    /// <summary>
    /// Renders a path figure using the native FillPath/StrokePath API with real bezier curves.
    /// </summary>
    // Reusable command buffer for path rendering to reduce GC pressure.
    private List<float>? _pathCommandBuffer;
    private List<Point>? _flattenedSegmentPoints;
    private float[]? _pathCommandArray;

    private float[] CopyPathCommands(List<float> commands)
    {
        var destination = GetPathCommandArray(commands.Count);
        commands.CopyTo(destination, 0);
        return destination;
    }

    private float[] GetPathCommandArray(int required)
    {
        if (_pathCommandArray is null || _pathCommandArray.Length < required)
        {
            var capacity = 128;
            while (capacity < required)
            {
                capacity = checked(capacity * 2);
            }

            _pathCommandArray = new float[capacity];
        }

        return _pathCommandArray;
    }

    private void AppendFlattenedStrokeSegments(List<float> commands, PathFigure figure, double tolerance, double ox, double oy)
    {
        var points = _flattenedSegmentPoints ??= new List<Point>();
        var current = figure.StartPoint;
        foreach (var segment in figure.Segments)
        {
            points.Clear();
            current = PathGeometry.FlattenSegment(segment, current, tolerance, points);
            for (int i = 0; i < points.Count; i++)
            {
                bool smoothJoin = segment.IsSmoothJoin || (i > 0 && segment is not PolyLineSegment);
                commands.Add(6f);
                commands.Add((segment.IsStroked ? 1 : 0) | (smoothJoin ? 2 : 0));
                commands.Add(0f);
                commands.Add((float)(points[i].X + ox));
                commands.Add((float)(points[i].Y + oy));
            }
        }
    }

    private ReadOnlySpan<Point> GetDashedCurvePoints(PathFigure figure, double tolerance)
    {
        var frozen = figure.IsFrozen;
        FlattenedDashFigure? cached = null;
        if (frozen && s_frozenDashFigures.TryGetValue(figure, out cached) && cached.Tolerance == tolerance)
            return cached.Points;

        var points = _flattenedSegmentPoints ??= new List<Point>();
        points.Clear();
        var current = figure.StartPoint;
        foreach (var segment in figure.Segments)
            current = PathGeometry.FlattenSegment(segment, current, tolerance, points);

        // Keep one exact tolerance per frozen figure. Zoom and DPI changes
        // can still request their own points from the reusable scratch list.
        if (frozen && cached is null)
            s_frozenDashFigures.GetOrAdd(figure,
                static (_, state) => new(state.Tolerance, state.Points.ToArray()),
                (Tolerance: tolerance, Points: points));

        return CollectionsMarshal.AsSpan(points);
    }

    private float[] BuildDashedCurveCommands(
        PathFigure figure, double tolerance, double ox, double oy, out int commandCount)
    {
        var points = GetDashedCurvePoints(figure, tolerance);
        if (points.IsEmpty)
        {
            commandCount = 0;
            return [];
        }

        bool closed = figure.IsClosed;
        int lineLength = checked(points.Length * 3);
        commandCount = checked(lineLength + (closed ? 1 : 0));
        var commands = GetPathCommandArray(commandCount);
        if (Vector128.IsHardwareAccelerated && points.Length >= 32)
        {
            WriteDashedCurveCommands(points, commands.AsSpan(0, lineLength), ox, oy);
        }
        else
        {
            int index = 0;
            foreach (ref readonly var point in points)
            {
                commands[index++] = 0f; // LineTo
                commands[index++] = (float)(point.X + ox);
                commands[index++] = (float)(point.Y + oy);
            }
        }
        if (closed) commands[lineLength] = 5f; // ClosePath

        return commands;
    }

    private static void WriteDashedCurveCommands(
        ReadOnlySpan<Point> points, Span<float> commands, double ox, double oy)
    {
        // Preserve double-precision translation before narrowing to the native float format.
        var coordinates = MemoryMarshal.Cast<Point, Vector128<double>>(points);
        var output = MemoryMarshal.Cast<float, DashedCurveLineCommand>(commands);
        var offset = Vector128.Create(ox, oy);
        for (int i = 0; i + 1 < coordinates.Length; i += 2)
        {
            var translated = Vector128.Narrow(coordinates[i] + offset, coordinates[i + 1] + offset);
            output[i] = new(translated.GetElement(0), translated.GetElement(1));
            output[i + 1] = new(translated.GetElement(2), translated.GetElement(3));
        }
        if ((points.Length & 1) != 0)
        {
            ref readonly var last = ref points[^1];
            output[^1] = new((float)(last.X + ox), (float)(last.Y + oy));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct DashedCurveLineCommand(float x, float y)
    {
        public readonly float Tag = 0; // LineTo
        public readonly float X = x;
        public readonly float Y = y;
    }

    private void DrawPathFigureNative(Brush? brush, Pen? pen, PathFigure figure, FillRule fillRule, Rect geoBounds)
    {
        if (_svgDiagActive)
            _svgDrawPathNativeCount++;

        // Build command buffer: tag 0 = LineTo [0,x,y], tag 1 = BezierTo [1,cp1x,cp1y,cp2x,cp2y,ex,ey]
        long pathBuildStart = _svgDiagActive ? Stopwatch.GetTimestamp() : 0;

        var ox = Offset.X;
        var oy = Offset.Y;

        float[] cmdArray;
        int commandCount;
        if (pen?.DashStyle.Dashes.Count > 0 && FigureHasCurves(figure))
        {
            cmdArray = BuildDashedCurveCommands(
                figure, Math.Min(.0001, DevicePathTolerance() / 1600), ox, oy, out commandCount);
            if (commandCount == 0) return;
        }
        else
        {
            _pathCommandBuffer ??= new List<float>(128);
            var cmds = _pathCommandBuffer;
            cmds.Clear();
            AppendFigureSegments(cmds, figure, figure.StartPoint, ox, oy);
            if (cmds.Count == 0) return;

            // AppendFigureSegments emits only explicit segments. ClosePath
            // supplies the final edge back to the start of the figure.
            if (figure.IsClosed) cmds.Add(5f);
            commandCount = cmds.Count;
            cmdArray = CopyPathCommands(cmds);
        }

        float startX = (float)(figure.StartPoint.X + ox);
        float startY = (float)(figure.StartPoint.Y + oy);
        float bx = (float)(geoBounds.X + ox), by = (float)(geoBounds.Y + oy);
        float bw = (float)geoBounds.Width, bh = (float)geoBounds.Height;
        if (_svgDiagActive)
            _svgPathBuildTicks += Stopwatch.GetTimestamp() - pathBuildStart;

        if (brush != null && figure.IsFilled)
        {
            long brushStart = _svgDiagActive ? Stopwatch.GetTimestamp() : 0;
            var nativeBrush = GetNativeBrush(brush, bx, by, bw, bh);
            if (_svgDiagActive)
                _svgGetBrushTicks += Stopwatch.GetTimestamp() - brushStart;

            if (nativeBrush != null)
            {
                int rule = fillRule == FillRule.Nonzero ? 1 : 0;
                long nativeStart = _svgDiagActive ? Stopwatch.GetTimestamp() : 0;
                _renderTarget.FillPath(startX, startY, cmdArray, commandCount, nativeBrush, rule);
                if (_svgDiagActive)
                    _svgNativeCallTicks += Stopwatch.GetTimestamp() - nativeStart;
            }
        }

        if (pen?.Brush != null)
        {
            long brushStart = _svgDiagActive ? Stopwatch.GetTimestamp() : 0;
            var strokeBrush = GetNativeStrokeBrush(pen, bx, by, bw, bh);
            if (_svgDiagActive)
                _svgGetBrushTicks += Stopwatch.GetTimestamp() - brushStart;

            if (strokeBrush != null)
            {
                Span<float> scratch = stackalloc float[InlineDashCapacity];
                if (!TryCreateNativeDash(pen, scratch, out var dashPattern, out var dashOff)) return;
                var cap = dashPattern.IsEmpty ? pen.StartLineCap : pen.DashCap;
                int nativeLineCap = cap switch
                {
                    PenLineCap.Round => 2,
                    PenLineCap.Square => 1,
                    _ => 0,
                };
                long nativeStart = _svgDiagActive ? Stopwatch.GetTimestamp() : 0;
                _renderTarget.StrokePathSpan(startX, startY, cmdArray.AsSpan(0, commandCount), strokeBrush,
                    (float)pen.Thickness, figure.IsClosed, (int)pen.LineJoin, (float)pen.MiterLimit, nativeLineCap,
                    dashPattern, dashOff);
                if (_svgDiagActive)
                    _svgNativeCallTicks += Stopwatch.GetTimestamp() - nativeStart;
            }
        }
    }

    /// <summary>
    /// Renders a path figure as a polygon (all segments flattened to line points).
    /// </summary>
    // Reusable point buffer for polygon flattening to reduce GC pressure.
    private List<Point>? _polygonPointBuffer;

    private void DrawPathFigurePolygon(Brush? brush, Pen? pen, PathFigure figure, FillRule fillRule, Rect geoBounds)
        => DrawPathFigurePolygon(brush, pen, figure, fillRule, geoBounds, out _, out _);

    private void DrawPathFigurePolygon(Brush? brush, Pen? pen, PathFigure figure, FillRule fillRule, Rect geoBounds,
        out double appliedSnapDx, out double appliedSnapDy)
    {
        appliedSnapDx = 0;
        appliedSnapDy = 0;

        if (_svgDiagActive)
            _svgDrawPathPolygonCount++;

        _polygonPointBuffer ??= new List<Point>(64);
        _polygonPointBuffer.Clear();
        var points = _polygonPointBuffer;
        points.Add(figure.StartPoint);
        var currentPoint = figure.StartPoint;
        bool hasCurvedSegments = false;

        foreach (var segment in figure.Segments)
        {
            if (segment is LineSegment lineSeg)
            {
                points.Add(lineSeg.Point);
                currentPoint = lineSeg.Point;
            }
            else if (segment is PolyLineSegment polyLine)
            {
                foreach (var point in polyLine.Points)
                {
                    points.Add(point);
                    currentPoint = point;
                }
            }
            else if (segment is ArcSegment arc)
            {
                hasCurvedSegments = true;
                var arcPoints = GetArcPoints(currentPoint, arc);
                points.AddRange(arcPoints);
                currentPoint = arc.Point;
            }
            else if (segment is BezierSegment bezier)
            {
                hasCurvedSegments = true;
                var bezierPoints = GetBezierPoints(currentPoint, bezier.Point1, bezier.Point2, bezier.Point3);
                points.AddRange(bezierPoints);
                currentPoint = bezier.Point3;
            }
            else if (segment is PolyBezierSegment polyBezier)
            {
                hasCurvedSegments = true;
                var pts = polyBezier.Points;
                for (int i = 0; i + 2 < pts.Count; i += 3)
                {
                    var bezierPoints = GetBezierPoints(currentPoint, pts[i], pts[i + 1], pts[i + 2]);
                    points.AddRange(bezierPoints);
                    currentPoint = pts[i + 2];
                }
            }
            else if (segment is QuadraticBezierSegment quad)
            {
                hasCurvedSegments = true;
                var quadPoints = GetQuadBezierPoints(currentPoint, quad.Point1, quad.Point2);
                points.AddRange(quadPoints);
                currentPoint = quad.Point2;
            }
            else if (segment is PolyQuadraticBezierSegment polyQuad)
            {
                hasCurvedSegments = true;
                var pts = polyQuad.Points;
                for (int i = 0; i + 1 < pts.Count; i += 2)
                {
                    var quadPoints = GetQuadBezierPoints(currentPoint, pts[i], pts[i + 1]);
                    points.AddRange(quadPoints);
                    currentPoint = pts[i + 1];
                }
            }
        }

        // Axis-aligned figures are snapped so their DEVICE-space stroke phase is
        // crisp. The old contract here ("managed rounds to the nearest integer,
        // native DrawPolygon adds 0.5 for odd widths") is dead: the Impeller
        // stroke path applies no such shift, so integer-rounded coordinates
        // parked every 1px line exactly on a pixel BOUNDARY — anti-aliasing then
        // splits it across two ~60% columns and a 1px stroke reads as a fuzzy
        // 2px one.
        //
        // The snap therefore happens in device pixels (native scale × DPI folded
        // in) and picks the phase from the rounded device stroke width: odd
        // widths get a half-pixel center, even widths an integer center,
        // fill-only polygons an integer edge. Under rotation/skew "axis-aligned"
        // has no device meaning and the snap is skipped, as it is for diagonal
        // segments, so anti-aliased diagonals render at their natural weight.
        bool isAxisAligned = !hasCurvedSegments && IsAxisAlignedPath(points);

        // 纯色多边形将视口位移留在变换中，使原生路径缓存可跨平移复用同一份坐标。
        bool translateOffset = (brush is null or SolidColorBrush) &&
            (pen?.Brush is null or SolidColorBrush) && (Offset.X != 0 || Offset.Y != 0);
        double pointOffsetX = translateOffset ? 0 : Offset.X;
        double pointOffsetY = translateOffset ? 0 : Offset.Y;
        int coordinateCount = checked(points.Count * 2);
        float[]? rentedCoordinates = null;
        Span<float> pointArray = coordinateCount <= 256
            ? stackalloc float[coordinateCount]
            : (rentedCoordinates = ArrayPool<float>.Shared.Rent(coordinateCount)).AsSpan(0, coordinateCount);
        try
        {
            double snapDx = 0, snapDy = 0;
            bool hasStroke = pen?.Brush != null && pen.Thickness > 0;
            if (isAxisAligned && points.Count > 0
                && TryComputeAxisAlignedSnap(
                    points[0].X + Offset.X, points[0].Y + Offset.Y,
                    hasStroke ? pen!.Thickness : 0.0, hasStroke,
                    out snapDx, out snapDy))
            {
                appliedSnapDx = snapDx;
                appliedSnapDy = snapDy;
                for (int i = 0; i < points.Count; i++)
                {
                    pointArray[i * 2] = (float)(points[i].X + pointOffsetX + snapDx);
                    pointArray[i * 2 + 1] = (float)(points[i].Y + pointOffsetY + snapDy);
                }
            }
            else
            {
                for (int i = 0; i < points.Count; i++)
                {
                    pointArray[i * 2] = (float)(points[i].X + pointOffsetX);
                    pointArray[i * 2 + 1] = (float)(points[i].Y + pointOffsetY);
                }
            }

            var ox = Offset.X;
            var oy = Offset.Y;
            float bx = (float)(geoBounds.X + ox), by = (float)(geoBounds.Y + oy);
            float bw = (float)geoBounds.Width, bh = (float)geoBounds.Height;

            if (translateOffset)
            {
                // 原生栈右乘，先通过现有线性部分换算位移，保持 (point + Offset) * current。
                float nativeDx = (float)(ox * _currentNativeMatrix[0] + oy * _currentNativeMatrix[2]);
                float nativeDy = (float)(ox * _currentNativeMatrix[1] + oy * _currentNativeMatrix[3]);
                _renderTarget.PushTransformTranslation(nativeDx, nativeDy);
            }
            try
            {
                if (brush != null && figure.IsFilled && points.Count >= 3)
                {
                    int rule = fillRule == FillRule.Nonzero ? 1 : 0;
                    var nativeBrush = GetNativeBrush(brush, bx, by, bw, bh);
                    if (nativeBrush != null)
                    {
                        _renderTarget.FillPolygon(pointArray, nativeBrush, rule);
                    }
                }

                if (pen?.Brush != null && points.Count >= 2)
                {
                    var strokeBrush = GetNativeStrokeBrush(pen, bx, by, bw, bh);
                    if (strokeBrush != null)
                    {
                        _renderTarget.DrawPolygon(pointArray, strokeBrush, (float)pen.Thickness, figure.IsClosed, (int)pen.LineJoin, (float)pen.MiterLimit);
                    }
                }
            }
            finally
            {
                if (translateOffset) _renderTarget.PopTransform();
            }
        }
        finally
        {
            if (rentedCoordinates is not null)
                ArrayPool<float>.Shared.Return(rentedCoordinates);
        }
    }

    /// <summary>
    /// Computes the translation that parks an axis-aligned polygon figure on the crisp
    /// device-pixel phase, folding the mirrored native transform and the render target's
    /// DPI scale into the calculation. Returns false when the accumulated transform
    /// rotates or skews (axis alignment has no device meaning there) — callers then
    /// draw unsnapped.
    /// </summary>
    private bool TryComputeAxisAlignedSnap(
        double baseX, double baseY, double strokeThickness, bool hasStroke,
        out double snapDx, out double snapDy)
    {
        double m11 = 1, m12 = 0, m21 = 0, m22 = 1, tdx = 0, tdy = 0;
        if (_nativeTransformDepth > 0)
        {
            m11 = _currentNativeMatrix[0];
            m12 = _currentNativeMatrix[1];
            m21 = _currentNativeMatrix[2];
            m22 = _currentNativeMatrix[3];
            tdx = _currentNativeMatrix[4];
            tdy = _currentNativeMatrix[5];
        }

        return ComputeAxisAlignedSnap(
            baseX, baseY, strokeThickness, hasStroke,
            m11, m12, m21, m22, tdx, tdy,
            _renderTarget.DpiScaleX, _renderTarget.DpiScaleY,
            out snapDx, out snapDy);
    }

    /// <summary>
    /// Device-phase snap arithmetic for axis-aligned polygon figures, separated from
    /// the drawing-context state so it is testable. The returned offsets are in the
    /// caller's (pre-transform) coordinate space and are applied uniformly to every
    /// point of the figure, preserving segment lengths.
    /// </summary>
    /// <remarks>
    /// The native renderer multiplies coordinates by transform × dpiScale, so the
    /// device-space center of a stroked line is <c>coord·scale·dpi + translate·dpi</c>.
    /// A stroke whose rounded device width is ODD is crispest with its center on a
    /// half-pixel (covers a whole pixel column exactly); an EVEN width wants an
    /// integer center (covers whole columns on both sides). A fill-only polygon wants
    /// its EDGE on an integer. Getting this phase wrong is not subtle: a 1px line
    /// centered on a pixel boundary is split by anti-aliasing into two half-covered
    /// columns and visibly reads as a blurry 2px line.
    /// </remarks>
    internal static bool ComputeAxisAlignedSnap(
        double baseX, double baseY, double strokeThickness, bool hasStroke,
        double m11, double m12, double m21, double m22, double tdx, double tdy,
        double dpiScaleX, double dpiScaleY,
        out double snapDx, out double snapDy)
    {
        snapDx = 0;
        snapDy = 0;

        // Rotation / skew / mirroring / degenerate scale: no meaningful device phase.
        if (Math.Abs(m12) > 1e-6 || Math.Abs(m21) > 1e-6) return false;
        if (!(m11 > 0) || !(m22 > 0) || !double.IsFinite(m11) || !double.IsFinite(m22)) return false;
        // A live scale must move the whole figure continuously. Snapping each
        // figure at its changing device phase makes icon parts jump separately.
        if (Math.Abs(m11 - 1) > 1e-6 || Math.Abs(m22 - 1) > 1e-6) return false;

        var dpiX = dpiScaleX > 0 && double.IsFinite(dpiScaleX) ? dpiScaleX : 1.0;
        var dpiY = dpiScaleY > 0 && double.IsFinite(dpiScaleY) ? dpiScaleY : 1.0;
        var sx = m11 * dpiX;
        var sy = m22 * dpiY;
        if (!(sx > 0) || !(sy > 0) || !double.IsFinite(sx) || !double.IsFinite(sy)) return false;

        var devX = baseX * sx + tdx * dpiX;
        var devY = baseY * sy + tdy * dpiY;
        if (!double.IsFinite(devX) || !double.IsFinite(devY)) return false;

        double targetX, targetY;
        if (hasStroke && strokeThickness > 0)
        {
            targetX = SnapStrokeCenter(devX, strokeThickness * sx);
            targetY = SnapStrokeCenter(devY, strokeThickness * sy);
        }
        else
        {
            targetX = Math.Round(devX);
            targetY = Math.Round(devY);
        }

        snapDx = (targetX - devX) / sx;
        snapDy = (targetY - devY) / sy;
        return double.IsFinite(snapDx) && double.IsFinite(snapDy);
    }

    /// <summary>
    /// Snaps a device-space stroke center-line coordinate to the phase matching its
    /// device-space width: odd rounded widths → half-pixel center, even → integer center.
    /// </summary>
    internal static double SnapStrokeCenter(double deviceCoord, double deviceWidth)
    {
        if (!(deviceWidth > 0) || !double.IsFinite(deviceWidth))
            return Math.Round(deviceCoord);

        return RoundWidthPreferOdd(deviceWidth) % 2 == 1
            ? Math.Floor(deviceCoord) + 0.5
            : Math.Round(deviceCoord);
    }

    /// <summary>
    /// Rounds a device stroke width to whole pixels for the phase decision. Exact
    /// midpoints (x.5) resolve toward the ODD neighbour: at e.g. 1.5px the half-pixel
    /// phase renders one full column with light side bleed (reads as one line) while
    /// the integer phase renders two 75% columns (reads as a fuzzy pair).
    /// </summary>
    internal static int RoundWidthPreferOdd(double deviceWidth)
    {
        var floor = Math.Floor(deviceWidth);
        var frac = deviceWidth - floor;
        var lower = Math.Max(0, (int)floor);
        if (frac > 0.5 + 1e-9) return lower + 1;
        if (frac < 0.5 - 1e-9) return Math.Max(1, lower);
        return lower % 2 == 1 ? lower : lower + 1;
    }

    /// <summary>
    /// Checks whether all consecutive point pairs form axis-aligned (horizontal or vertical) segments.
    /// </summary>
    private static bool IsAxisAlignedPath(List<Point> points)
    {
        for (int i = 0; i < points.Count - 1; i++)
        {
            var p1 = points[i];
            var p2 = points[i + 1];
            // Segment is axis-aligned if either X or Y is the same
            if (Math.Abs(p1.X - p2.X) > 0.001 && Math.Abs(p1.Y - p2.Y) > 0.001)
                return false;
        }
        return true;
    }

    private const double FlatteningTolerance = 0.25;

    // Bitmap alpha contract: the framework hands STRAIGHT (non-premultiplied)
    // BGRA8 to the native bitmap-upload ABI on every backend, and each backend
    // premultiplies internally where its blend requires (D3D12 on upload, Vulkan
    // while packing replay staging, software blends straight). There is
    // deliberately no managed per-backend premultiply predicate here — that
    // would make the upper layer aware of which backend is active, the exact
    // coupling this contract removes.

    private List<Point> GetBezierPoints(Point p0, Point p1, Point p2, Point p3)
    {
        var points = new List<Point>();
        FlattenCubicBezier(points, p0.X, p0.Y, p1.X, p1.Y, p2.X, p2.Y, p3.X, p3.Y, 0);
        return points;
    }

    private static void FlattenCubicBezier(List<Point> points,
        double x0, double y0, double x1, double y1,
        double x2, double y2, double x3, double y3, int depth)
    {
        if (depth > 10)
        {
            points.Add(new Point(x3, y3));
            return;
        }

        // Flatness test: distance of control points from the chord
        double dx = x3 - x0, dy = y3 - y0;
        double len2 = dx * dx + dy * dy;
        double d1, d2;
        if (len2 < 1e-10)
        {
            d1 = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
            d2 = Math.Sqrt((x2 - x0) * (x2 - x0) + (y2 - y0) * (y2 - y0));
        }
        else
        {
            double invLen = 1.0 / Math.Sqrt(len2);
            double nx = -dy * invLen, ny = dx * invLen;
            d1 = Math.Abs(nx * (x1 - x0) + ny * (y1 - y0));
            d2 = Math.Abs(nx * (x2 - x0) + ny * (y2 - y0));
        }

        if (d1 + d2 <= FlatteningTolerance)
        {
            points.Add(new Point(x3, y3));
            return;
        }

        // De Casteljau subdivision at t=0.5
        double m01x = (x0 + x1) * 0.5, m01y = (y0 + y1) * 0.5;
        double m12x = (x1 + x2) * 0.5, m12y = (y1 + y2) * 0.5;
        double m23x = (x2 + x3) * 0.5, m23y = (y2 + y3) * 0.5;
        double m012x = (m01x + m12x) * 0.5, m012y = (m01y + m12y) * 0.5;
        double m123x = (m12x + m23x) * 0.5, m123y = (m12y + m23y) * 0.5;
        double mx = (m012x + m123x) * 0.5, my = (m012y + m123y) * 0.5;

        FlattenCubicBezier(points, x0, y0, m01x, m01y, m012x, m012y, mx, my, depth + 1);
        FlattenCubicBezier(points, mx, my, m123x, m123y, m23x, m23y, x3, y3, depth + 1);
    }

    private List<Point> GetQuadBezierPoints(Point p0, Point p1, Point p2)
    {
        // Promote to cubic: cp1 = p0 + 2/3*(p1-p0), cp2 = p2 + 2/3*(p1-p2)
        var cp1x = p0.X + 2.0 / 3.0 * (p1.X - p0.X);
        var cp1y = p0.Y + 2.0 / 3.0 * (p1.Y - p0.Y);
        var cp2x = p2.X + 2.0 / 3.0 * (p1.X - p2.X);
        var cp2y = p2.Y + 2.0 / 3.0 * (p1.Y - p2.Y);
        return GetBezierPoints(p0, new Point(cp1x, cp1y), new Point(cp2x, cp2y), p2);
    }

    private List<Point> GetArcPoints(Point start, ArcSegment arc)
    {
        var points = new List<Point>();
        var end = arc.Point;
        var rx = arc.Size.Width;
        var ry = arc.Size.Height;

        // Handle degenerate cases
        if (rx == 0 || ry == 0 || (start.X == end.X && start.Y == end.Y))
        {
            points.Add(end);
            return points;
        }

        // Convert endpoint parameterization to center parameterization
        // Based on SVG arc implementation algorithm
        var dx = (start.X - end.X) / 2;
        var dy = (start.Y - end.Y) / 2;

        var rotationAngle = arc.RotationAngle * Math.PI / 180;
        var cosAngle = Math.Cos(rotationAngle);
        var sinAngle = Math.Sin(rotationAngle);

        var x1p = cosAngle * dx + sinAngle * dy;
        var y1p = -sinAngle * dx + cosAngle * dy;

        // Ensure radii are large enough
        var x1pSq = x1p * x1p;
        var y1pSq = y1p * y1p;
        var rxSq = rx * rx;
        var rySq = ry * ry;

        var lambda = x1pSq / rxSq + y1pSq / rySq;
        if (lambda > 1)
        {
            var sqrtLambda = Math.Sqrt(lambda);
            rx *= sqrtLambda;
            ry *= sqrtLambda;
            rxSq = rx * rx;
            rySq = ry * ry;
        }

        // Calculate center point
        // Per SVG spec: sign is positive when fA != fS
        var sign = (arc.IsLargeArc != (arc.SweepDirection == SweepDirection.Clockwise)) ? 1 : -1;
        var sq = Math.Max(0, (rxSq * rySq - rxSq * y1pSq - rySq * x1pSq) / (rxSq * y1pSq + rySq * x1pSq));
        var coef = sign * Math.Sqrt(sq);

        var cxp = coef * rx * y1p / ry;
        var cyp = -coef * ry * x1p / rx;

        var cx = cosAngle * cxp - sinAngle * cyp + (start.X + end.X) / 2;
        var cy = sinAngle * cxp + cosAngle * cyp + (start.Y + end.Y) / 2;

        // Calculate start and end angles
        var startAngle = Math.Atan2((y1p - cyp) / ry, (x1p - cxp) / rx);
        var endAngle = Math.Atan2((-y1p - cyp) / ry, (-x1p - cxp) / rx);

        var deltaAngle = endAngle - startAngle;

        // Adjust delta angle based on sweep direction
        if (arc.SweepDirection == SweepDirection.Clockwise && deltaAngle < 0)
            deltaAngle += 2 * Math.PI;
        else if (arc.SweepDirection == SweepDirection.Counterclockwise && deltaAngle > 0)
            deltaAngle -= 2 * Math.PI;

        // Adaptive segment count based on arc size and sweep angle
        var circumference = Math.Abs(deltaAngle) * Math.Max(rx, ry);
        var segments = Math.Clamp((int)(circumference / FlatteningTolerance), 4, 256);
        for (int i = 1; i <= segments; i++)
        {
            var t = i / (double)segments;
            var angle = startAngle + deltaAngle * t;

            var px = rx * Math.Cos(angle);
            var py = ry * Math.Sin(angle);

            var x = cosAngle * px - sinAngle * py + cx;
            var y = sinAngle * px + cosAngle * py + cy;

            points.Add(new Point(x, y));
        }

        return points;
    }

    /// <inheritdoc />
    public override void DrawImage(ImageSource imageSource, Rect rectangle)
        => DrawImage(imageSource, rectangle, BitmapScalingMode.Unspecified);

    /// <inheritdoc />
    public override void DrawImage(ImageSource imageSource, Rect rectangle, BitmapScalingMode scalingMode)
    {
        if (_closed || imageSource == null) return;

        // Stamped for the source the CALLER named, before any of the substitutions below can
        // replace it: the raster branch may hand GetNativeBitmap a downscaled thumbnail and the
        // animated branch a frame, and neither of those is the instance an idle element is about to
        // reclaim. The stamp is what tells that element's reclaim "somebody is still drawing this",
        // so it has to name the shared source, not the renderer's private stand-in for it.
        imageSource.MarkDrawn();

        // Video surface fast path: when the source is a D3DImage backed by a
        // NativeVideoSurface, skip the bitmap-cache machinery entirely and
        // dispatch straight to jalium_render_target_draw_video_surface so the
        // GPU samples the staged texture in-place. Stage 1 wires this; stage 2
        // backends (Software done, D3D12 / Vulkan pending) make it visible.
        if (imageSource is Jalium.UI.Interop.D3DImage d3dImage)
        {
            if (!d3dImage.IsFrontBufferAvailable || d3dImage.NativeHandle == nint.Zero) return;
            if (d3dImage.ResourceType == Jalium.UI.Interop.D3DResourceType.NativeVideoSurface)
            {
                var rx = (float)(rectangle.X + Offset.X);
                var ry = (float)(rectangle.Y + Offset.Y);
                _renderTarget.DrawVideoSurface(d3dImage.NativeHandle, rx, ry,
                    (float)rectangle.Width, (float)rectangle.Height, 1.0f, scalingMode);
                return;
            }
            // Other D3DResourceType kinds (IDirect3DSurface9 legacy / D3D11 / VkImage /
            // AHardwareBuffer) are not yet implemented — silently no-op until the
            // corresponding stages land. Callers should prefer NativeVideoSurface.
            return;
        }

        // Handle vector image sources by rendering the Drawing tree directly.
        // Source viewport is used instead of geometry bounds — for SVG, the
        // viewport is the (0, 0, width, height) rect that determines the
        // intended whitespace around content. Using geometry bounds would
        // stretch the visible geometry to fill the target rect, breaking
        // centering (e.g. settings cog) and clipping content positioned at
        // the viewport edges (e.g. notification bell decorations).
        if (TryResolveVectorImageSource(imageSource, out var vectorDrawing, out var vectorViewport, new Size(rectangle.Width, rectangle.Height)))
        {
            var drawing = vectorDrawing!;
            // All concrete plans of one SVG share one native raster slot. Keep
            // the drawing identity in the key checks so canvas/image embedding
            // at the same size cannot reuse each other's coordinate system.
            var vectorOwner = imageSource is DrawingImage { DrawOwner: { } owner } ? owner : imageSource;
            Size? svgViewportSize = imageSource is SvgImage ? new Size(rectangle.Width, rectangle.Height) : null;
            if (vectorViewport.IsEmpty || vectorViewport.Width <= 0 || vectorViewport.Height <= 0) return;

            // Rasterize at device-pixel resolution so the software anti-aliasing isn't
            // softened by a subsequent GPU upscale. An ancestor scale/rotate transform is
            // mirrored in _currentNativeMatrix, so fold its effective per-axis scale into
            // the raster size exactly as the bitmap-downscale branch below does. With no
            // in-tree transform sx=sy=1 and this matches a bare ceil(); the raster is then
            // drawn back at the logical rectangle size, so it is sampled 1:1 or minified,
            // never magnified. Clamped to bound memory under extreme zoom.
            // (Pure window DPI > 100% is applied by the native layer below the bitmap
            // upload, identical to the BitmapImage path, so it is intentionally not folded
            // here — matching the rest of the image pipeline rather than over-sampling.)
            double svgSx = Math.Sqrt(_currentNativeMatrix[0] * _currentNativeMatrix[0]
                                   + _currentNativeMatrix[1] * _currentNativeMatrix[1]);
            double svgSy = Math.Sqrt(_currentNativeMatrix[2] * _currentNativeMatrix[2]
                                   + _currentNativeMatrix[3] * _currentNativeMatrix[3]);
            if (svgSx <= 0 || double.IsNaN(svgSx)) svgSx = 1;
            if (svgSy <= 0 || double.IsNaN(svgSy)) svgSy = 1;
            svgSx = Math.Min(svgSx, 8.0);
            svgSy = Math.Min(svgSy, 8.0);
            var targetW = (int)Math.Ceiling(rectangle.Width * svgSx);
            var targetH = (int)Math.Ceiling(rectangle.Height * svgSy);
            if (targetW <= 0 || targetH <= 0) return;
            // Cap the raster buffer so a near-viewport SVG at extreme zoom can't OOM
            // (≤4096 per edge ≈ 64MB BGRA worst case); it degrades to slightly soft, not crash.
            const int MaxSvgRasterEdge = 4096;
            if (targetW > MaxSvgRasterEdge) targetW = MaxSvgRasterEdge;
            if (targetH > MaxSvgRasterEdge) targetH = MaxSvgRasterEdge;

            // ── Check cache: reuse rasterized BitmapImage if size matches ──
            // ...and if every bitmap baked into it still holds the pixels that were baked in. The
            // size compare alone served a DrawingImage's PRE-DECODE rasterization — an entirely
            // transparent buffer — for as long as the element kept its size, which for an icon in a
            // fixed cell is forever.
            if (_vectorDrawingCache.TryGetValue(vectorOwner, out var cached) &&
                cached.RasterizedBitmap != null &&
                cached.PixelWidth == targetW && cached.PixelHeight == targetH &&
                cached.SvgViewportSize == svgViewportSize &&
                ReferenceEquals(cached.SourceDrawing, drawing) &&
                cached.SourceGeneration == vectorOwner.ContentGeneration && cached.MatchesTouchedSourceGenerations())
            {
                // Cache hit — draw via the standard bitmap pipeline (< 0.1ms)
                var cachedNative = GetNativeBitmap(cached.RasterizedBitmap);
                if (cachedNative != null)
                {
                    var cx = (float)(rectangle.X + Offset.X);
                    var cy = (float)(rectangle.Y + Offset.Y);
                    _renderTarget.DrawBitmap(cachedNative, cx, cy, (float)rectangle.Width, (float)rectangle.Height, 1.0f, scalingMode);

                    var frameNum2 = System.Threading.Interlocked.Increment(ref s_svgFrameNumber);
                    if (frameNum2 <= 5 || frameNum2 % 300 == 0)
                        System.Diagnostics.Debug.WriteLine($"[SVG Perf] Frame #{frameNum2} | CACHE HIT | {targetW}x{targetH}");
                    return;
                }
            }

            if (_vectorDrawingCache.TryGetValue(vectorOwner, out var staleVector))
                DropVectorRaster(vectorOwner, staleVector);

            // ── Cache miss: rasterize SVG to BGRA pixel buffer ──
            _svgDiagStopwatch ??= new Stopwatch();
            _svgDiagStopwatch.Restart();
            _svgDiagActive = true;
            _svgDrawGeometryCount = 0;
            _svgDrawPathNativeCount = 0;
            _svgDrawPathPolygonCount = 0;
            _svgDrawCompoundCount = 0;
            _svgPushTransformCount = 0;
            _svgPopCount = 0;
            _svgGetBrushTicks = 0;
            _svgPathBuildTicks = 0;
            _svgNativeCallTicks = 0;
            _svgBoundsCalcTicks = 0;

            // Rasterize via CPU software renderer into a BGRA pixel buffer.
            //
            // The rasterizer records which inner bitmaps it sampled. That set is the entry's
            // staleness signal: this raster is a flat snapshot of sources that publish
            // asynchronously, and the very first rasterization of a URI-backed inner bitmap
            // necessarily happens before its decode has produced anything.
            var drawingGeneration = vectorOwner.ContentGeneration;
            var touchedSources = new HashSet<ImageSource>();
            var pixels = SoftwareVectorRasterizer.Rasterize(
                drawing, targetW, targetH, vectorViewport, touchedSources, svgViewportSize);
            BitmapImage? rasterized = null;
            if (pixels != null)
            {
                rasterized = BitmapImage.FromPixels(pixels, targetW, targetH, targetW * 4);
            }

            if (rasterized != null)
            {
                List<(ImageSource Source, long Generation)>? dependencies = null;
                if (touchedSources.Count > 0)
                {
                    dependencies = new List<(ImageSource, long)>(touchedSources.Count);
                    foreach (var touched in touchedSources)
                    {
                        dependencies.Add((touched, touched.ContentGeneration));
                    }
                }

                // Cache the BitmapImage — D3D12 resource lifecycle is managed by
                // the existing GetNativeBitmap / _bitmapCache pipeline.
                _vectorDrawingCache[vectorOwner] = new VectorDrawingCacheEntry
                {
                    RasterizedBitmap = rasterized,
                    PixelWidth = targetW,
                    PixelHeight = targetH,
                    SvgViewportSize = svgViewportSize,
                    SourceDrawing = drawing,
                    SourceGeneration = drawingGeneration,
                    TouchedSources = dependencies,
                };

                // Draw via standard bitmap pipeline
                var nativeBmp = GetNativeBitmap(rasterized);
                if (nativeBmp != null)
                {
                    var cx = (float)(rectangle.X + Offset.X);
                    var cy = (float)(rectangle.Y + Offset.Y);
                    _renderTarget.DrawBitmap(nativeBmp, cx, cy, (float)rectangle.Width, (float)rectangle.Height, 1.0f, scalingMode);
                }
            }
            else
            {
                // Fallback: direct rendering (slow path)
                var scaleX = rectangle.Width / vectorViewport.Width;
                var scaleY = rectangle.Height / vectorViewport.Height;

                var transform = new TransformGroup();
                transform.Add(new TranslateTransform { X = -vectorViewport.X, Y = -vectorViewport.Y });
                transform.Add(new ScaleTransform { ScaleX = scaleX, ScaleY = scaleY });
                transform.Add(new TranslateTransform { X = rectangle.X, Y = rectangle.Y });

                PushTransform(transform);
                drawing.RenderTo(this);
                Pop();
            }

            _svgDiagStopwatch.Stop();
            _svgDiagActive = false;
            var totalMs = _svgDiagStopwatch.Elapsed.TotalMilliseconds;

            var frameNum = System.Threading.Interlocked.Increment(ref s_svgFrameNumber);
            if (frameNum <= 10 || frameNum % 60 == 0)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[SVG Perf] Frame #{frameNum} | RASTERIZE | Total: {totalMs:F2}ms | " +
                    $"Size: {targetW}x{targetH} | " +
                    $"Cached: {(rasterized != null ? "yes" : "fallback")}");
            }
            return;
        }

        // ── Adaptive bitmap downscaling ──────────────────────────────────────
        // A large BitmapImage drawn into a small target (e.g. a 1855×848 PNG shown
        // as a 168×72 card thumbnail) would otherwise upload the full-resolution
        // texture and re-sample it on the GPU. Route static BitmapImages through the
        // downscale cache so the realized GPU texture matches the display size;
        // misses fall back to the full-res source for this frame and the thumbnail
        // is synthesized asynchronously for the next one. Drawn-larger / at-size /
        // small sources return false (no downscale → full-res), giving the adaptive
        // "display-size by default, full-res on demand" behaviour. WriteableBitmap
        // (video), AnimatedBitmap and vector sources are excluded by the is-check and
        // the earlier branches, so their fast paths are untouched.
        // Transform-space size, in the same units the downscale cache has always used: an
        // ancestor scale/rotate transform is mirrored in _currentNativeMatrix, so fold its
        // effective scale in. With no in-tree transform sx=sy=1 and this is identical to a bare
        // ceil(); a genuine minify (sx<1) is honoured as-is to avoid over-large buckets.
        GetTransformScale(out var sx, out var sy);
        int bucketTargetW = (int)Math.Ceiling(rectangle.Width * sx);
        int bucketTargetH = (int)Math.Ceiling(rectangle.Height * sy);

        ImageSource drawSource = imageSource;
        if (imageSource is BitmapImage downscaleCandidate &&
            downscaleCandidate.TryGetPixelSnapshot(out var candidateSnapshot) &&
            candidateSnapshot is not null)
        {
            if (bucketTargetW > 0 && bucketTargetH > 0 &&
                Jalium.UI.Media.Imaging.BitmapDownscaleCache.TryGetOrCreate(
                    downscaleCandidate, candidateSnapshot, bucketTargetW, bucketTargetH, out var thumb))
            {
                drawSource = thumb;
            }
        }

        // The decode hint is the TRUE device rect, so it additionally folds in this render
        // target's own DPI — which _currentNativeMatrix does not carry, because the native side
        // applies the DPI scale itself. Per render target rather than per process, so a window on
        // a 200% secondary monitor asks for 200% pixels while one on the 100% primary does not.
        var (deviceW, deviceH) = ToDeviceHint(bucketTargetW, bucketTargetH);

        var bitmap = GetNativeBitmap(drawSource, deviceW, deviceH);
        if (bitmap == null) return;

        // Pixel snapping disabled: pass the origin through so animated images move
        // smoothly at sub-pixel precision instead of stepping by whole pixels.
        var x = (float)(rectangle.X + Offset.X);
        var y = (float)(rectangle.Y + Offset.Y);
        var width = (float)rectangle.Width;
        var height = (float)rectangle.Height;

        _renderTarget.DrawBitmap(bitmap, x, y, width, height, 1.0f, scalingMode);
    }

    internal bool CanSkipBackdropUnderOpaqueFill =>
        !_closed && _opacityDepth == 0 && _nativeTransformDepth == 0 &&
        !_inLayerCapture && _offscreenCaptureBounds.Count == 0;

    /// <inheritdoc />
    public override void DrawBackdropEffect(
        Rect rectangle,
        IBackdropEffect effect,
        CornerRadius cornerRadius)
    {
        if (_closed) return;

        // Check if there's any effect to apply
        if (effect == null || !effect.HasEffect) return;

        // Pixel snapping disabled: pass the backdrop origin through unchanged.
        var x = (float)(rectangle.X + Offset.X);
        var y = (float)(rectangle.Y + Offset.Y);
        var width = (float)rectangle.Width;
        var height = (float)rectangle.Height;
        var normalizedCornerRadius = cornerRadius.Normalize(rectangle.Width, rectangle.Height);

        if (SimplifyBackdropEffects)
        {
            DrawSimplifiedBackdropEffect(x, y, width, height, cornerRadius, effect);
            return;
        }

        // Every IBackdropEffect parameter travels as one struct: blur kernel
        // family + sigma, the colour pipeline (brightness/contrast/saturation/
        // hue/grayscale/sepia/invert), tint with alpha, grain, opacity and the
        // per-corner rounding. The old string-based entry points could only
        // carry blur/tint/noise/saturation/luminosity and silently dropped the
        // rest. Native converts DIPs to physical pixels itself.
        var material = BackdropMaterialDesc.FromEffect(
            effect, x, y, width, height, in normalizedCornerRadius);
        _renderTarget.DrawBackdropMaterial(in material);
    }

    /// <summary>
    /// Begins capturing content into an offscreen bitmap for transition shader effects.
    /// Converts local bounds to screen coordinates using the current Offset.
    /// </summary>
    /// <param name="slot">0 = old content, 1 = new content.</param>
    /// <param name="localBounds">The transition area in local coordinates.</param>
    public void BeginTransitionCapture(int slot, Rect localBounds)
    {
        if (_closed || slot is < 0 or > 1) return;
        var x = (float)(localBounds.X + Offset.X);
        var y = (float)(localBounds.Y + Offset.Y);
        var width = (float)localBounds.Width;
        var height = (float)localBounds.Height;
        // End must only close a capture this scope actually opened. Native
        // transitions share their surfaces with effects and retained layers.
        bool opened = _offscreenCaptureBounds.Count == 0 &&
            float.IsFinite(x) && float.IsFinite(y) &&
            float.IsFinite(width) && float.IsFinite(height) && width > 0 && height > 0;
        _transitionCaptureScopes.Push((slot, opened));
        _suppressedTransitionSlots[slot] = !opened;
        if (!opened) return;
        _offscreenCaptureBounds.Push(new Rect(x, y, width, height));
        _renderTarget.BeginTransitionCapture(slot, x, y, width, height);
    }

    /// <summary>
    /// Ends capturing content for a transition slot and restores the main render target.
    /// </summary>
    /// <param name="slot">0 = old content, 1 = new content.</param>
    public void EndTransitionCapture(int slot)
    {
        if (_closed || _transitionCaptureScopes.Count == 0 || _transitionCaptureScopes.Peek().Slot != slot) return;
        if (!_transitionCaptureScopes.Pop().Opened) return;
        _renderTarget.EndTransitionCapture(slot);
        _offscreenCaptureBounds.Pop();
        _suppressedTransitionSlots[slot] = false;
    }

    /// <summary>
    /// Draws the transition shader effect blending old and new content bitmaps.
    /// </summary>
    /// <param name="localBounds">The transition area in local coordinates.</param>
    /// <param name="progress">Transition progress (0.0 - 1.0).</param>
    /// <param name="mode">Shader mode index (0-9).</param>
    public void DrawTransitionShader(Rect localBounds, float progress, int mode, float cornerRadius = 0f)
    {
        if (_closed || _suppressedTransitionSlots[0] || _suppressedTransitionSlots[1]) return;
        var x = (float)(localBounds.X + Offset.X);
        var y = (float)(localBounds.Y + Offset.Y);
        _renderTarget.DrawTransitionShader(x, y,
            (float)localBounds.Width, (float)localBounds.Height, progress, mode, cornerRadius);
    }

    /// <summary>
    /// Draws a previously captured transition bitmap.
    /// </summary>
    public void DrawCapturedTransition(int slot, Rect localBounds, float opacity)
    {
        if (_closed || slot is < 0 or > 1 || _suppressedTransitionSlots[slot]) return;
        var x = (float)(localBounds.X + Offset.X);
        var y = (float)(localBounds.Y + Offset.Y);
        _renderTarget.DrawCapturedTransition(slot, x, y,
            (float)localBounds.Width, (float)localBounds.Height, opacity);
    }

    /// <summary>
    /// Draws a liquid glass effect. Overrides the base <see cref="DrawingContext"/>
    /// entry point so the call survives the retained-mode recorder round-trip
    /// (the recorder captures the parameter object; on replay, the cached
    /// <see cref="DrawingReplayer"/> dispatches back here on the live target).
    /// </summary>
    public override void DrawLiquidGlass(LiquidGlassParameters parameters)
    {
        if (_closed || parameters is null) return;

        var rectangle = parameters.Rectangle;
        var x = (float)(rectangle.X + Offset.X);
        var y = (float)(rectangle.Y + Offset.Y);
        var width = (float)rectangle.Width;
        var height = (float)rectangle.Height;

        if (SimplifyBackdropEffects)
        {
            float overlayAlpha = Math.Clamp(
                parameters.TintOpacity > 0 ? parameters.TintOpacity : 0.22f,
                0.14f, 0.42f);
            FillTransientOverlay(
                x, y, width, height,
                parameters.CornerRadius, parameters.CornerRadius,
                parameters.TintR, parameters.TintG, parameters.TintB,
                overlayAlpha);
            return;
        }

        var neighborData = parameters.NeighborData is { } buffer
            ? new ReadOnlySpan<float>(buffer, 0, Math.Min(buffer.Length, parameters.NeighborCount * 5))
            : ReadOnlySpan<float>.Empty;

        _renderTarget.DrawLiquidGlass(
            x, y, width, height,
            parameters.CornerRadius, parameters.BlurRadius,
            parameters.RefractionAmount, parameters.ChromaticAberration,
            parameters.TintR, parameters.TintG, parameters.TintB, parameters.TintOpacity,
            parameters.LightX, parameters.LightY, parameters.HighlightBoost,
            parameters.ShapeType, parameters.ShapeExponent,
            parameters.NeighborCount, parameters.FusionRadius, neighborData);
    }

    /// <inheritdoc />
    public override void PushTransform(Transform transform)
    {
        if (_closed) return;

        if (_svgDiagActive)
            _svgPushTransformCount++;

        if (transform is TranslateTransform translate)
        {
            // Translation: handled via managed Offset (existing fast path)
            _stateStack.Push(new DrawingState(DrawingStateType.Transform, Offset));
            Offset = new Point(Offset.X + translate.X, Offset.Y + translate.Y);
        }
        else
        {
            // Non-translate transform: push native D2D1 matrix.
            // Drawing operations add managed Offset to coordinates before native,
            // so we compose: T(-offset) * transform * T(+offset) to apply
            // the transform in local space while coordinates are in screen space.
            var m = transform.Value;
            var ox = Offset.X;
            var oy = Offset.Y;

            // step 1: T(-offset) * transform
            // M' = T(-ox,-oy) * M
            var m11 = m.M11;
            var m12 = m.M12;
            var m21 = m.M21;
            var m22 = m.M22;
            var dx = -ox * m11 + -oy * m21 + m.OffsetX;
            var dy = -ox * m12 + -oy * m22 + m.OffsetY;

            // step 2: result * T(+offset)
            var finalDx = dx + ox;
            var finalDy = dy + oy;

            // --- Nested-transform fix --------------------------------------------
            // D3D12/Vulkan PushTransform append row-vector matrices:
            // native_new = native_old * incoming.
            // For nested visuals (outer pushed first, inner pushed second), the
            // expected row-vector apply order is P * inner * outer (inner applied
            // first, then outer). That requires LEFT-multiply on the stack:
            //   stack_new = incoming * stack_old
            // Pass these backends a conjugated matrix that, after RIGHT-multiply,
            // produces the same final state as LEFT-multiply:
            //   conjugate = current^-1 * incoming * current
            //   native_new = current * conjugate = incoming * current  ✓
            // Falls back to plain `incoming` when current is singular (e.g. zero
            // scale) — that's harmless because a singular accumulated transform
            // already collapses subsequent drawing anyway.
            var incoming = new Jalium.UI.Media.Matrix(m11, m12, m21, m22, finalDx, finalDy);
            var current = new Jalium.UI.Media.Matrix(
                _currentNativeMatrix[0], _currentNativeMatrix[1],
                _currentNativeMatrix[2], _currentNativeMatrix[3],
                _currentNativeMatrix[4], _currentNativeMatrix[5]);
            // D3D12 adds a native-only capture translation. Conjugate against the
            // actual outer capture for layers, effects AND transitions; a local
            // scale must not scale that translation. Nested effect scopes cannot
            // redirect native again, so the oldest origin remains authoritative.
            var nativeCurrent = current;
            if (_renderTarget.Backend == RenderBackend.D3D12 && _offscreenCaptureBounds.Count > 0)
            {
                var capture = _offscreenCaptureBounds.Last();
                nativeCurrent *= new Jalium.UI.Media.Matrix(
                    1, 0, 0, 1, -capture.X, -capture.Y);
            }

            Jalium.UI.Media.Matrix toNative;
            // Metal and Software use column-vector parent * child internally;
            // that already equals child * parent in our row-vector convention.
            // Conjugating again changes nested noncommuting transforms.
            if (_renderTarget.Backend is RenderBackend.Metal or RenderBackend.Software)
            {
                toNative = incoming;
            }
            else if (nativeCurrent.TryInvert(out var currentInv))
            {
                toNative = currentInv * incoming * nativeCurrent;
            }
            else
            {
                toNative = incoming;
            }

            _renderTarget.PushTransform(new float[]
            {
                (float)toNative.M11, (float)toNative.M12,
                (float)toNative.M21, (float)toNative.M22,
                (float)toNative.OffsetX, (float)toNative.OffsetY
            });
            _nativeTransformDepth++;

            // Save the previous matrix so Pop can restore it.
            _nativeMatrixStack.Push((double[])_currentNativeMatrix.Clone());

            // managed mirror tracks the LEFT-multiplied state (matches what
            // native ends up with after the conjugate is RIGHT-multiplied).
            var newState = incoming * current;
            _currentNativeMatrix[0] = newState.M11;
            _currentNativeMatrix[1] = newState.M12;
            _currentNativeMatrix[2] = newState.M21;
            _currentNativeMatrix[3] = newState.M22;
            _currentNativeMatrix[4] = newState.OffsetX;
            _currentNativeMatrix[5] = newState.OffsetY;

            _stateStack.Push(new DrawingState(DrawingStateType.NativeTransform, Point.Zero));
        }
    }

    /// <summary>
    /// Explicit implementation of ITransformDrawingContext.PushTransform.
    /// Composes the transform with the requested origin offset and forwards to
    /// the typed PushTransform.
    /// </summary>
    void ITransformDrawingContext.PushTransform(Transform transform, double originX, double originY)
    {
        if (originX != 0 || originY != 0)
        {
            // Compose: T(-origin) * transform * T(+origin)
            var m = transform.Value;
            var pre = new Matrix(1, 0, 0, 1, -originX, -originY);
            var post = new Matrix(1, 0, 0, 1, originX, originY);
            var combined = Matrix.Multiply(Matrix.Multiply(pre, m), post);
            PushTransform(new MatrixTransform(combined));
        }
        else
        {
            PushTransform(transform);
        }
    }

    /// <summary>
    /// Explicit implementation of ITransformDrawingContext.PopTransform.
    /// </summary>
    void ITransformDrawingContext.PopTransform()
    {
        Pop();
    }

    /// <inheritdoc />
    public override void PushClip(Geometry clipGeometry)
    {
        if (_closed || clipGeometry == null) return;

        if (clipGeometry is Jalium.UI.Styling.CssRoundedRectangleGeometry cssRounded)
        {
            var reference = cssRounded.ClipReferenceRect;
            var offsetReference = new Rect(reference.X + Offset.X, reference.Y + Offset.Y, reference.Width, reference.Height);
            var native = new NativeEllipticalClip(offsetReference, cssRounded.Radii, cssRounded.ClipEdges);
            if (_renderTarget.TryPushEllipticalRectClip(native))
            {
                var cull = ResolveBoundsClip(offsetReference, cssRounded.ClipEdges, GetBoundsClipLimit());
                PushClipBounds(cull);
                _stateStack.Push(new DrawingState(DrawingStateType.Clip, Point.Zero));
                return;
            }
            Jalium.UI.Styling.CssDiagnostics.Report("border-radius", Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                typeof(RenderTargetDrawingContext), "this native backend does not implement two-axis corner clipping");
            if (cssRounded.Radii.IsCircular)
                clipGeometry = new RectangleGeometry(cssRounded.Rect, cssRounded.Radii.Circular);
        }

        if (clipGeometry.Bounds.IsEmpty)
        {
            PushBoundsClip(Rect.Empty, null);
            return;
        }

        // Bake geometry transforms into one compound path. A clip captures the
        // transform at push time and must keep holes and child winding together.
        if ((_renderTarget.Backend == RenderBackend.Metal && clipGeometry is not RectangleGeometry) ||
            clipGeometry is GeometryGroup or CombinedGeometry || clipGeometry.Transform is { Value.IsIdentity: false })
        {
            var flattened = GeometryComposition.FlattenChild(clipGeometry, DevicePathTolerance());
            flattened.FillRule = clipGeometry is GeometryGroup group ? group.FillRule :
                clipGeometry is PathGeometry pg ? pg.FillRule :
                clipGeometry is StreamGeometry sg ? sg.FillRule : flattened.FillRule;
            if (TryPushGeometryPathClip(flattened)) return;
            clipGeometry = flattened;
        }

        if (clipGeometry is PathGeometry path && path.Figures.Count > 0)
        {
            if (TryPushGeometryPathClip(path)) return;
        }

        var rectangleGeometry = clipGeometry as RectangleGeometry;
        var bounds = rectangleGeometry is
            {
                BoundsClipEdges: not ClipEdges.All,
                BoundsClipRect.IsEmpty: false
            }
            ? rectangleGeometry.BoundsClipRect
            : clipGeometry.Bounds;
        PushBoundsClip(bounds, rectangleGeometry);
    }

    internal override void PushRectangleClip(Rect bounds)
    {
        if (!_closed) PushBoundsClip(bounds, null);
    }

    private void PushBoundsClip(Rect bounds, RectangleGeometry? rectangleGeometry)
    {
        if (bounds.IsEmpty)
        {
            PushClipBounds(new Rect(0, 0, 0, 0));
            _renderTarget.PushClip(0, 0, 0, 0);
            _stateStack.Push(new DrawingState(DrawingStateType.Clip, Point.Zero));
            return;
        }

        var offsetBounds = new Rect(
            bounds.X + Offset.X,
            bounds.Y + Offset.Y,
            bounds.Width,
            bounds.Height);
        if (rectangleGeometry is { BoundsClipEdges: not ClipEdges.All })
        {
            offsetBounds = ResolveBoundsClip(
                offsetBounds,
                rectangleGeometry.BoundsClipEdges,
                GetBoundsClipLimit());
        }

        var exactLeft = offsetBounds.Left;
        var exactTop = offsetBounds.Top;
        var exactRight = offsetBounds.Right;
        var exactBottom = offsetBounds.Bottom;

        var (x, y, w, h) = SnapHardClipRect(exactLeft, exactTop, exactRight, exactBottom);

        // Rounded clips get the EXACT rect instead. Their backend counterpart is an
        // antialiased SDF coverage mask evaluated per fragment (rounded_clip.hlsli,
        // sampled by every batched pixel shader), and that mask must sit on the true
        // geometric boundary. Handing it the outward-expanded rect — which this
        // method used to do for both paths — made the antialiased clip up to 1px
        // LOOSER than the real one, so clipped content survived a row past where it
        // should have stopped, at full coverage.
        //
        // That produced a bright 1px seam wherever a ClipToBounds Border held an
        // Image under a gradient scrim: the scrim is an ordinary fill and stopped on
        // its own exact AA edge, while the Image rode the loosened mask one row
        // further and showed through unscrimmed. The backend still expands the
        // scissor itself (D3D12RenderTarget::EmitRoundedClipPair), so the hard cull
        // stays conservative while the mask stays exact.
        //
        // Snapping this one INWARD as well was tried for the pale rim along the corner arcs
        // and is NOT the answer: the rim survived unchanged (it is not clipped content
        // reaching past the fill) and the inward snap cost a row of the image at the top
        // edge, trading a bright seam for a dark one. Leave it exact.
        var ex = (float)exactLeft;
        var ey = (float)exactTop;
        var ew = (float)Math.Max(0, exactRight - exactLeft);
        var eh = (float)Math.Max(0, exactBottom - exactTop);

        var clipRect = new Rect(exactLeft, exactTop, Math.Max(0, exactRight - exactLeft), Math.Max(0, exactBottom - exactTop));
        PushClipBounds(clipRect);

        if (rectangleGeometry is { } rectGeom)
        {
            if (rectGeom.HasPerCornerRadii)
            {
                var (tl, tr, br, bl) = NormalizePerCornerRadii(ew, eh,
                    rectGeom.CornerRadius.TopLeft,
                    rectGeom.CornerRadius.TopRight,
                    rectGeom.CornerRadius.BottomRight,
                    rectGeom.CornerRadius.BottomLeft);
                _renderTarget.PushPerCornerRoundedRectClip(ex, ey, ew, eh, tl, tr, br, bl);
            }
            else if (rectGeom.RadiusX > 0 || rectGeom.RadiusY > 0)
            {
                var (rx, ry) = NormalizeRoundedRectRadii(ew, eh, rectGeom.RadiusX, rectGeom.RadiusY);
                _renderTarget.PushRoundedRectClip(ex, ey, ew, eh, rx, ry);
            }
            else
            {
                _renderTarget.PushClip(x, y, w, h);
            }
        }
        else
        {
            _renderTarget.PushClip(x, y, w, h);
        }

        _stateStack.Push(new DrawingState(DrawingStateType.Clip, Point.Zero));
    }

    private bool TryPushGeometryPathClip(PathGeometry path)
    {
        _pathCommandBuffer ??= new List<float>(128);
        _pathCommandBuffer.Clear();
        var commands = _pathCommandBuffer;
        foreach (var figure in path.Figures)
        {
            if (!figure.IsFilled) continue;
            commands.Add(2f);
            commands.Add((float)(figure.StartPoint.X + Offset.X));
            commands.Add((float)(figure.StartPoint.Y + Offset.Y));
            AppendFigureSegments(commands, figure, figure.StartPoint, Offset.X, Offset.Y,
                nativeArcs: _renderTarget.Backend == RenderBackend.Metal);
            if (figure.IsClosed) commands.Add(5f);
        }
        if (commands.Count == 0)
        {
            _renderTarget.PushClip(0, 0, 0, 0);
            PushClipBounds(new Rect(0, 0, 0, 0));
        }
        else
        {
            if (!_renderTarget.TryPushPathClip(0, 0, CopyPathCommands(commands), commands.Count,
                path.FillRule == FillRule.Nonzero ? 1 : 0)) return false;
            var b = path.Bounds;
            PushClipBounds(new Rect(b.X + Offset.X, b.Y + Offset.Y, b.Width, b.Height));
        }
        _stateStack.Push(new DrawingState(DrawingStateType.Clip, Point.Zero));
        return true;
    }

    /// <summary>
    /// Snaps a hard (scissor-only) clip rectangle to whole pixels.
    ///
    /// Aliased clips have NO antialiased mask behind them — the scissor rectangle is
    /// the visual boundary itself. An integer scissor cannot represent a fractional
    /// clip edge, so some rounding is unavoidable, and both fixed directions have
    /// shipped as visible defects:
    ///
    ///  - OUTWARD (Floor start / Ceiling end) let un-antialiased content — bitmap
    ///    quads sample pixel centers at full coverage — survive a whole row past the
    ///    clip. That was the bright 1px seam an Image under a gradient scrim showed
    ///    at the bottom of a ClipToBounds host, pulsing while an animation swept the
    ///    fraction.
    ///  - INWARD (Ceiling start / Floor end) shaved the first row/column of content
    ///    sitting flush against the clip origin. A 1px chip border inside a
    ///    ScrollViewer whose layout landed on a fractional Y lost its entire top
    ///    edge: the stroke's only pixel row fell wholly outside the scissor while
    ///    the bottom/right edges survived, so every sub-pixel layout rendered a
    ///    border with a missing side.
    ///
    /// Round-to-NEAREST bounds both failure modes at half a pixel and matches the
    /// straight-edge policy the rounded-clip path already settled on (native
    /// EmitRoundedClipPair): hard clip edges land on the nearest pixel boundary, so
    /// flush content keeps its first row whenever the majority of that row is inside
    /// the clip, and leakage past the true edge can never reach a full-coverage row.
    ///
    /// A clip thinner than one pixel must not collapse to nothing: rounding both
    /// edges to the same boundary would erase a 0.4px-tall region entirely, and a
    /// caller that asked to clip to a hairline still expects to see the hairline.
    /// Such a rect widens to the one whole pixel a scissor can express.
    /// </summary>
    internal static (float X, float Y, float W, float H) SnapHardClipRect(
        double exactLeft, double exactTop, double exactRight, double exactBottom)
    {
        var x = (float)Math.Round(exactLeft);
        var y = (float)Math.Round(exactTop);
        var w = (float)Math.Round(exactRight) - x;
        var h = (float)Math.Round(exactBottom) - y;

        if (w <= 0 && exactRight > exactLeft)
        {
            w = 1f;
        }
        if (h <= 0 && exactBottom > exactTop)
        {
            h = 1f;
        }

        return (x, y, w, h);
    }

    /// <summary>
    /// Pushes a rounded-rect clip using element bounds and corner radius.
    /// </summary>
    public void PushRoundedRectClip(Rect bounds, CornerRadius cornerRadius)
    {
        if (_closed) return;

        var x = (float)(bounds.X + Offset.X);
        var y = (float)(bounds.Y + Offset.Y);
        var w = (float)bounds.Width;
        var h = (float)bounds.Height;

        var clipRect = new Rect(x, y, w, h);
        PushClipBounds(clipRect);

        bool perCorner =
            cornerRadius.TopLeft != cornerRadius.TopRight ||
            cornerRadius.TopRight != cornerRadius.BottomRight ||
            cornerRadius.BottomRight != cornerRadius.BottomLeft;
        if (perCorner)
        {
            var (tl, tr, br, bl) = NormalizePerCornerRadii(w, h,
                cornerRadius.TopLeft, cornerRadius.TopRight,
                cornerRadius.BottomRight, cornerRadius.BottomLeft);
            _renderTarget.PushPerCornerRoundedRectClip(x, y, w, h, tl, tr, br, bl);
        }
        else
        {
            var r = (float)cornerRadius.TopLeft;
            _renderTarget.PushRoundedRectClip(x, y, w, h, r, r);
        }
        _stateStack.Push(new DrawingState(DrawingStateType.Clip, Point.Zero));
    }

    /// <inheritdoc />
    public void PushPerCornerRoundedRectClip(Rect bounds, CornerRadius cornerRadius)
    {
        if (_closed) return;

        var x = (float)(bounds.X + Offset.X);
        var y = (float)(bounds.Y + Offset.Y);
        var w = (float)bounds.Width;
        var h = (float)bounds.Height;

        var clipRect = new Rect(x, y, w, h);
        PushClipBounds(clipRect);

        var (tl, tr, br, bl) = NormalizePerCornerRadii(w, h,
            cornerRadius.TopLeft, cornerRadius.TopRight,
            cornerRadius.BottomRight, cornerRadius.BottomLeft);
        _renderTarget.PushPerCornerRoundedRectClip(x, y, w, h, tl, tr, br, bl);
        _stateStack.Push(new DrawingState(DrawingStateType.Clip, Point.Zero));
    }

    /// <inheritdoc />
    public override void PushOpacity(double opacity)
    {
        if (_closed) return;

        _renderTarget.PushOpacity((float)opacity);
        _stateStack.Push(new DrawingState(DrawingStateType.Opacity, Point.Zero));
        _opacityDepth++;
    }

    /// <summary>
    /// Sets the current shape type for subsequent SDF rect draw calls.
    /// Call with (0, 0) to reset to default rounded rectangle mode.
    /// </summary>
    /// <param name="type">0 = RoundedRect, 1 = SuperEllipse.</param>
    /// <param name="n">SuperEllipse exponent (e.g. 4.0 for squircle).</param>
    public override void SetShapeType(int type, float n)
    {
        if (_closed) return;
        _renderTarget.SetShapeType(type, n);
    }

    /// <summary>
    /// Punches a transparent rectangular hole using the current offset and clip stack.
    /// </summary>
    public void PunchTransparentRect(Rect rectangle)
    {
        if (_closed) return;

        var x = (float)Math.Round(rectangle.X + Offset.X);
        var y = (float)Math.Round(rectangle.Y + Offset.Y);
        var width = (float)Math.Round(rectangle.Width);
        var height = (float)Math.Round(rectangle.Height);

        if (width <= 0 || height <= 0)
            return;

        _renderTarget.PunchTransparentRect(x, y, width, height);
    }

    /// <summary>
    /// Pops the most recent opacity from the opacity stack.
    /// </summary>
    public void PopOpacity()
    {
        if (_closed) return;

        // Pop from our state stack if the top is opacity
        if (_stateStack.Count > 0 && _stateStack.Peek().Type == DrawingStateType.Opacity)
        {
            _stateStack.Pop();
            if (_opacityDepth > 0) _opacityDepth--;
        }
        _renderTarget.PopOpacity();
    }

    /// <inheritdoc />
    public override void Pop()
    {
        if (_closed || _stateStack.Count == 0) return;

        if (_svgDiagActive)
            _svgPopCount++;

        var state = _stateStack.Pop();
        switch (state.Type)
        {
            case DrawingStateType.Transform:
                Offset = state.SavedOffset;
                break;
            case DrawingStateType.NativeTransform:
                _nativeTransformDepth--;
                if (_nativeMatrixStack.Count > 0)
                {
                    var prev = _nativeMatrixStack.Pop();
                    Array.Copy(prev, _currentNativeMatrix, 6);
                }
                _renderTarget.PopTransform();
                break;
            case DrawingStateType.Clip:
                if (_clipBoundsStack.Count > 0)
                {
                    _clipBoundsStack.Pop();
                }
                _renderTarget.PopClip();
                break;
            case DrawingStateType.Opacity:
                if (_opacityDepth > 0) _opacityDepth--;
                _renderTarget.PopOpacity();
                break;
            case DrawingStateType.ViewportOnly:
                if (_clipBoundsStack.Count > 0)
                {
                    _clipBoundsStack.Pop();
                }
                // No native PopClip — ViewportOnly only affects managed culling
                break;
        }
    }

    /// <summary>
    /// Pushes a dirty region clip that restricts D2D rendering AND managed viewport
    /// culling to the specified rectangle. Uses the native PushClip for GPU-side
    /// clipping and updates <see cref="CurrentClipBounds"/> for
    /// <see cref="Visual.ShouldRenderChild"/> viewport culling.
    /// </summary>
    internal void PushDirtyRegionClip(Rect dirtyRegion)
    {
        if (_closed) return;

        // Pixel-snap OUTWARD (floor/ceil) — exactly the box the ALIASED GPU scissor below
        // covers, hence (clamped by that scissor) exactly the box ClearBackground clears on a
        // partial frame. Computed once so the SAME snapped box feeds both the managed cull clip
        // and the native scissor: if they diverge a cleared edge pixel can be culled-but-not-
        // repainted, which blinks grazing Path icons every frame an animation drives the clip.
        double snapX = Math.Floor(dirtyRegion.X);
        double snapY = Math.Floor(dirtyRegion.Y);
        double snapW = Math.Ceiling(dirtyRegion.X + dirtyRegion.Width) - snapX;
        double snapH = Math.Ceiling(dirtyRegion.Y + dirtyRegion.Height) - snapY;

        // CULL clip (the managed culling hint read by Visual.ShouldRenderChild AND
        // DrawingReplayer) = the snapped box grown by a sub-pixel epsilon on every side, so an
        // element flush against the snapped integer boundary still STRICTLY overlaps under
        // Rect.IntersectsWith. This makes the cull clip a guaranteed SUPERSET of the cleared
        // pixels; the native renderer owns the REAL clip via PushClipAliased below, so an
        // over-large managed cull hint is always safe (over-cull = harmless overdraw).
        PushClipBounds(new Rect(
            snapX - ClipCullEpsilon,
            snapY - ClipCullEpsilon,
            snapW + 2 * ClipCullEpsilon,
            snapH + 2 * ClipCullEpsilon));

        // GPU scissor — TIGHT and unchanged: the same floor/ceil-snapped integer box, NO
        // epsilon. ALIASED mode = hard pixel boundary, no semi-transparent edge seams.
        _renderTarget.PushClipAliased((float)snapX, (float)snapY, (float)snapW, (float)snapH);
        _stateStack.Push(new DrawingState(DrawingStateType.Clip, Point.Zero));
    }

    /// <summary>
    /// Pops a dirty region clip previously pushed by <see cref="PushDirtyRegionClip"/>.
    /// </summary>
    internal void PopDirtyRegionClip()
    {
        if (_closed) return;
        Pop();
    }

    // ========================================================================
    // Per-draw PushEffect / PopEffect — nestable capture-and-shader scopes.
    // Distinct from the element-level capture that Visual.Render orchestrates
    // around a UIElement.Effect: this one is caller-driven, so per-glyph
    // animation or selective effect regions can opt in explicitly.
    // ========================================================================

    /// <inheritdoc />
    public override void PushEffect(IEffect effect, Rect captureBounds)
    {
        if (_closed || effect == null || !effect.HasEffect || SimplifyElementEffects) return;

        var padding = effect.EffectPadding;

        // Capture region = element bounds inflated by effect padding (shadows,
        // glows etc. draw outside the element). Apply current Offset so the
        // capture sits at the right screen position.
        var left = captureBounds.X + Offset.X - padding.Left;
        var top = captureBounds.Y + Offset.Y - padding.Top;
        var right = captureBounds.X + Offset.X + captureBounds.Width + padding.Right;
        var bottom = captureBounds.Y + Offset.Y + captureBounds.Height + padding.Bottom;

        // Pixel-snap the capture bounds, same as Visual.Render does, so changing
        // a continuous parameter (e.g. animated blur radius) doesn't re-sample
        // sub-pixel edges every frame.
        var snappedLeft = (float)Math.Floor(left);
        var snappedTop = (float)Math.Floor(top);
        var snappedRight = (float)Math.Ceiling(right);
        var snappedBottom = (float)Math.Ceiling(bottom);
        var captureW = Math.Max(0f, snappedRight - snappedLeft);
        var captureH = Math.Max(0f, snappedBottom - snappedTop);

        if (captureW <= 0 || captureH <= 0) return;

        // Store the FULL capture region — see PushedEffect's xml doc for why.
        // (X, Y) is the screen-space top-left of the capture region (with
        // padding). (W, H) is the full capture size. CaptureX/CaptureY match
        // X/Y, giving uvOffset = 0 so ApplyElementEffect samples the offscreen
        // texture starting from its top-left and covers the entire blurred area.
        _effectStack.Push(new PushedEffect(effect,
            snappedLeft, snappedTop, captureW, captureH,
            snappedLeft, snappedTop));

        BeginEffectCapture(snappedLeft, snappedTop, captureW, captureH);
    }

    /// <inheritdoc />
    public override void PopEffect()
    {
        if (_closed || _effectStack.Count == 0) return;

        var entry = _effectStack.Pop();
        EndEffectCapture();
        ApplyElementEffect(entry.Effect,
            entry.X, entry.Y, entry.W, entry.H,
            entry.CaptureX, entry.CaptureY);
    }

    // ========================================================================
    // Element Effect Capture & Rendering
    // ========================================================================

    /// <summary>
    /// Begins capturing element content into an offscreen bitmap for effect processing.
    /// </summary>
    /// <remarks>
    /// <paramref name="x"/>/<paramref name="y"/>/<paramref name="w"/>/<paramref name="h"/> are
    /// in the current managed drawing space (Offset-included, BEFORE the live native
    /// matrix), like every other draw call. Under a non-identity native matrix the
    /// capture must still cover the element's whole SCREEN footprint (a scaled-up
    /// element overflows its untransformed rect), so the screen-space AABB is
    /// computed here and recorded for <see cref="ApplyElementEffect"/>; whether the
    /// AABB or the untransformed rect is handed to native depends on which space
    /// the backend expects — see <see cref="NativeEffectCaptureRectIsPostTransform"/>.
    /// </remarks>
    public void BeginEffectCapture(float x, float y, float w, float h)
        => BeginEffectCaptureCore(x, y, w, h, required: false);

    bool IAlphaMaskDrawingContext.SupportsAlphaMasks => !_closed && _renderTarget.SupportsAlphaMasks();

    bool IBlendDrawingContext.SupportsBlendModes => !_closed && _renderTarget.SupportsBlendModes();
    void IBlendDrawingContext.BeginBlendCapture(Rect bounds) =>
        BeginEffectCaptureCore((float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height, required: true);
    void IBlendDrawingContext.EndBlendCapture() => EndEffectCapture();
    void IBlendDrawingContext.CompositeBlendCapture(CssBlendMode mode, Rect bounds)
    {
        if (!_closed) _renderTarget.CompositeBlendCapture(mode, bounds);
    }

    double IAlphaMaskDrawingContext.AlphaMaskRasterScale => Math.Max(_renderTarget.DpiScaleX, _renderTarget.DpiScaleY) *
        Math.Max(1, Math.Max(Math.Sqrt(_currentNativeMatrix[0] * _currentNativeMatrix[0] + _currentNativeMatrix[1] * _currentNativeMatrix[1]),
            Math.Sqrt(_currentNativeMatrix[2] * _currentNativeMatrix[2] + _currentNativeMatrix[3] * _currentNativeMatrix[3])));

    void IAlphaMaskDrawingContext.BeginAlphaMaskCapture(Rect bounds) =>
        BeginEffectCaptureCore((float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height, required: true);

    void IAlphaMaskDrawingContext.EndAlphaMaskCapture() => EndEffectCapture();

    void IAlphaMaskDrawingContext.ApplyAlphaMask(byte[] coverage, int width, int height, Rect maskBounds, Rect captureBounds)
    {
        if (!_closed) _renderTarget.ApplyAlphaMask(coverage, width, height, maskBounds, captureBounds);
    }

    private void BeginEffectCaptureCore(float x, float y, float w, float h, bool required)
    {
        if (_closed) return;
        if (SimplifyElementEffects && !required)
        {
            _effectCaptureSuppressions.Push(true);
            return;
        }
        // Swap the cull source from the dirty-region/viewport clip to the
        // capture rect for the capture's duration — see CurrentClipBounds.
        // Stored in SURFACE space (the exact PushClipBounds mapping) so it
        // survives transform pushes inside the capture; grown by the same
        // sub-pixel epsilon as the dirty-region cull clip so float round-trip
        // error can never cull content flush against the capture edge.
        // Balanced in EndEffectCapture.
        var captureRect = new Rect(
            x - ClipCullEpsilon,
            y - ClipCullEpsilon,
            w + 2 * ClipCullEpsilon,
            h + 2 * ClipCullEpsilon);
        _effectCaptureCullOverrideStack.Push(_nativeTransformDepth > 0
            ? TransformRectAabb(captureRect,
                _currentNativeMatrix[0], _currentNativeMatrix[1],
                _currentNativeMatrix[2], _currentNativeMatrix[3],
                _currentNativeMatrix[4], _currentNativeMatrix[5])
            : captureRect);
        _effectCaptureCullSuspendDepth++;

        float nativeX = x, nativeY = y, nativeW = w, nativeH = h;
        var frame = new EffectCaptureFrame(x, y, w, h, Transformed: false);
        if (TryGetActiveNativeTransform(out var liveMatrix))
        {
            var screenRect = ComputeScreenEffectCaptureRect(
                new Rect(x, y, w, h), liveMatrix,
                _renderTarget.DpiScaleX, _renderTarget.DpiScaleY);
            frame = new EffectCaptureFrame(screenRect.X, screenRect.Y,
                screenRect.Width, screenRect.Height, Transformed: true);
            if (NativeEffectCaptureRectIsPostTransform)
            {
                nativeX = (float)screenRect.X;
                nativeY = (float)screenRect.Y;
                nativeW = (float)screenRect.Width;
                nativeH = (float)screenRect.Height;
            }
        }
        _effectCaptureFrameStack.Push(frame);
        _offscreenCaptureBounds.Push(new Rect(frame.ScreenX, frame.ScreenY, frame.ScreenWidth, frame.ScreenHeight));
        try
        {
            if (required) _renderTarget.BeginAlphaMaskCapture(nativeX, nativeY, nativeW, nativeH);
            else _renderTarget.BeginEffectCapture(nativeX, nativeY, nativeW, nativeH);
            _effectCaptureSuppressions.Push(false);
        }
        catch
        {
            _offscreenCaptureBounds.Pop();
            _effectCaptureFrameStack.Pop();
            _effectCaptureCullOverrideStack.Pop();
            _effectCaptureCullSuspendDepth--;
            throw;
        }
    }

    /// <summary>
    /// Ends capturing element content and restores the main render target.
    /// </summary>
    public void EndEffectCapture()
    {
        if (_closed) return;
        if (_effectCaptureSuppressions.TryPop(out var suppressed) && suppressed)
        {
            return;
        }
        if (_effectCaptureCullSuspendDepth > 0)
            _effectCaptureCullSuspendDepth--;
        if (_effectCaptureCullOverrideStack.Count > 0)
            _effectCaptureCullOverrideStack.Pop();
        if (_effectCaptureFrameStack.Count > 0)
        {
            _lastEndedEffectCapture = _effectCaptureFrameStack.Pop();
            _offscreenCaptureBounds.Pop();
        }
        else
        {
            _lastEndedEffectCapture = default;
        }
        _renderTarget.EndEffectCapture();
    }

    /// <summary>
    /// True when the native backend treats the rect handed to its effect capture as
    /// POST-transform (screen) space: D3D12's <c>BeginOffscreenCapture</c> composes
    /// <c>T(-x,-y)</c> on top of the live transform stack and sizes the texture by
    /// <c>(w,h)</c> directly, so under a live matrix it needs the screen-space AABB
    /// or the transformed content overflows / lands outside the texture. Vulkan
    /// (OffscreenBegin marker) and the software rasterizer map the incoming rect
    /// through the live transform themselves and must keep receiving the
    /// untransformed rect — feeding them the AABB would transform it twice.
    /// </summary>
    private bool NativeEffectCaptureRectIsPostTransform =>
        _renderTarget.Backend == RenderBackend.D3D12;

    /// <summary>
    /// Returns the live native matrix when a non-identity non-translate transform is
    /// active (surface = drawing × matrix), false at identity so the untransformed
    /// fast paths stay bit-identical to their historical behaviour.
    /// </summary>
    private bool TryGetActiveNativeTransform(out Jalium.UI.Media.Matrix matrix)
    {
        matrix = Jalium.UI.Media.Matrix.Identity;
        if (_nativeTransformDepth <= 0)
            return false;

        var m11 = _currentNativeMatrix[0];
        var m12 = _currentNativeMatrix[1];
        var m21 = _currentNativeMatrix[2];
        var m22 = _currentNativeMatrix[3];
        var dx = _currentNativeMatrix[4];
        var dy = _currentNativeMatrix[5];
        const double eps = 1e-6;
        if (Math.Abs(m11 - 1.0) < eps && Math.Abs(m12) < eps &&
            Math.Abs(m21) < eps && Math.Abs(m22 - 1.0) < eps &&
            Math.Abs(dx) < eps && Math.Abs(dy) < eps)
        {
            return false;
        }

        matrix = new Jalium.UI.Media.Matrix(m11, m12, m21, m22, dx, dy);
        return true;
    }

    /// <summary>
    /// Screen-space capture rect for an untransformed capture rect under
    /// <paramref name="matrix"/>: the transformed AABB, snapped OUTWARD to the
    /// physical pixel grid. The snap is what keeps the composite crisp — the
    /// composite samples the capture texture at
    /// <c>texel = (screenPixelCentre − captureOrigin) × dpi</c>, so an origin on the
    /// pixel grid puts every sample on a texel centre (a 1:1 copy) instead of a
    /// bilinear blend of neighbours that softens text and vector edges.
    /// </summary>
    internal static Rect ComputeScreenEffectCaptureRect(
        Rect captureRect, Jalium.UI.Media.Matrix matrix, double dpiScaleX, double dpiScaleY)
    {
        var aabb = TransformRectAabb(captureRect,
            matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.OffsetX, matrix.OffsetY);
        double sx = dpiScaleX > 0 ? dpiScaleX : 1.0;
        double sy = dpiScaleY > 0 ? dpiScaleY : 1.0;
        double left = Math.Floor(aabb.X * sx) / sx;
        double top = Math.Floor(aabb.Y * sy) / sy;
        double right = Math.Ceiling((aabb.X + aabb.Width) * sx) / sx;
        double bottom = Math.Ceiling((aabb.Y + aabb.Height) * sy) / sy;
        return new Rect(left, top, Math.Max(0.0, right - left), Math.Max(0.0, bottom - top));
    }

    /// <summary>
    /// Per-axis scale magnitudes of an affine matrix and the average used to scale
    /// isotropic effect quantities (blur radius, corner radii). Matches the native
    /// backends' own convention (Vulkan scales its shadow radius/sigma by the same
    /// average of the column norms).
    /// </summary>
    internal static void GetTransformScales(Jalium.UI.Media.Matrix matrix,
        out double scaleX, out double scaleY, out double average)
    {
        scaleX = Math.Sqrt(matrix.M11 * matrix.M11 + matrix.M12 * matrix.M12);
        scaleY = Math.Sqrt(matrix.M21 * matrix.M21 + matrix.M22 * matrix.M22);
        average = 0.5 * (scaleX + scaleY);
    }

    /// <summary>
    /// Test seam: the frame recorded by the most recent EndEffectCapture.
    /// </summary>
    internal EffectCaptureFrame LastEndedEffectCaptureForTests => _lastEndedEffectCapture;

    /// <summary>
    /// Applies the given element effect to the captured content and draws the result.
    /// Dispatches to the appropriate native rendering method based on concrete effect type.
    /// </summary>
    /// <remarks>
    /// Under a live non-identity native matrix the capture texture already holds the
    /// element transformed once (screen space). Compositing it through the live matrix
    /// again would transform it twice, so this neutralizes the matrix for the duration
    /// of the native call (pushes its inverse — the same trick DrawText uses to
    /// rasterize glyphs at screen resolution) and hands native SCREEN-space geometry:
    /// the AABB of the transformed element rect, the shadow/glow offsets mapped through
    /// the linear part, circular radii scaled by the average (or CSS X/Y radii by their
    /// corresponding axis scales), and a UV
    /// offset relative to the screen-space capture origin recorded at
    /// <see cref="BeginEffectCapture"/>. Rotation/skew degrade to the AABB for the
    /// analytic shadow shape (the content composite stays exact) — the same
    /// approximation the Vulkan backend applies natively.
    /// </remarks>
    public void ApplyElementEffect(IEffect effect, float x, float y, float w, float h,
        float captureOriginX = 0, float captureOriginY = 0,
        float cornerTL = 0, float cornerTR = 0, float cornerBR = 0, float cornerBL = 0)
        => ApplyElementEffectInternal(effect, x, y, w, h,
            captureOriginX, captureOriginY,
            cornerTL, cornerTR, cornerBR, cornerBL, null, null);

    public void ApplyCssTextShadowsOnly(IEffect shadows,
        float x, float y, float w, float h, float captureOriginX, float captureOriginY)
        => ApplyElementEffectInternal(shadows, x, y, w, h,
            captureOriginX, captureOriginY,
            0, 0, 0, 0, null, null, textShadowOnly: true);

    /// <inheritdoc />
    public void ApplyElementEffectElliptical(IEffect effect, float x, float y, float w, float h,
        float captureOriginX, float captureOriginY,
        float topLeftX, float topLeftY, float topRightX, float topRightY,
        float bottomRightX, float bottomRightY, float bottomLeftX, float bottomLeftY)
        => ApplyElementEffectEllipticalWithBorder(effect, x, y, w, h,
            captureOriginX, captureOriginY,
            topLeftX, topLeftY, topRightX, topRightY,
            bottomRightX, bottomRightY, bottomLeftX, bottomLeftY, default);

    /// <inheritdoc />
    public void ApplyElementEffectEllipticalWithBorder(IEffect effect, float x, float y, float w, float h,
        float captureOriginX, float captureOriginY,
        float topLeftX, float topLeftY, float topRightX, float topRightY,
        float bottomRightX, float bottomRightY, float bottomLeftX, float bottomLeftY,
        Thickness borderThickness)
    {
        var radii = new Jalium.UI.Styling.CssUsedBorderRadii(
            new(topLeftX, topLeftY), new(topRightX, topRightY),
            new(bottomRightX, bottomRightY), new(bottomLeftX, bottomLeftY));
        var contour = new NativeEllipticalClip(new Rect(x, y, w, h), radii, ClipEdges.All);
        static double Edge(double value) => double.IsFinite(value) && value > 0 ? value : 0;
        var border = new Thickness(Edge(borderThickness.Left), Edge(borderThickness.Top),
            Edge(borderThickness.Right), Edge(borderThickness.Bottom));
        var innerRect = new Rect(x + border.Left, y + border.Top,
            Math.Max(0, w - border.Left - border.Right),
            Math.Max(0, h - border.Top - border.Bottom));
        var insetContour = new NativeEllipticalClip(innerRect, radii.Inset(border), ClipEdges.All);
        ApplyElementEffectInternal(effect, x, y, w, h,
            captureOriginX, captureOriginY,
            topLeftX, topRightX, bottomRightX, bottomLeftX, contour, insetContour);
    }

    public void PaintCssShadowLayers(IEffect shadows, bool inset,
        float x, float y, float w, float h,
        float topLeftX, float topLeftY, float topRightX, float topRightY,
        float bottomRightX, float bottomRightY, float bottomLeftX, float bottomLeftY,
        Thickness borderThickness)
    {
        var radii = new Jalium.UI.Styling.CssUsedBorderRadii(
            new(topLeftX, topLeftY), new(topRightX, topRightY),
            new(bottomRightX, bottomRightY), new(bottomLeftX, bottomLeftY));
        var contour = new NativeEllipticalClip(new Rect(x, y, w, h), radii, ClipEdges.All);
        static double Edge(double value) => double.IsFinite(value) && value > 0 ? value : 0;
        var border = new Thickness(Edge(borderThickness.Left), Edge(borderThickness.Top),
            Edge(borderThickness.Right), Edge(borderThickness.Bottom));
        var innerRect = new Rect(x + border.Left, y + border.Top,
            Math.Max(0, w - border.Left - border.Right),
            Math.Max(0, h - border.Top - border.Bottom));
        var insetContour = new NativeEllipticalClip(innerRect, radii.Inset(border), ClipEdges.All);
        ApplyElementEffectInternal(shadows, x, y, w, h, x, y,
            topLeftX, topRightX, bottomRightX, bottomLeftX,
            contour, insetContour, paintInsetLayer: inset);
    }

    private void ApplyElementEffectInternal(IEffect effect, float x, float y, float w, float h,
        float captureOriginX, float captureOriginY,
        float cornerTL, float cornerTR, float cornerBR, float cornerBL,
        NativeEllipticalClip? ellipticalContour, NativeEllipticalClip? insetContour,
        bool? paintInsetLayer = null, bool textShadowOnly = false)
    {
        if (_closed || effect == null || SimplifyElementEffects) return;

        if (!TryGetActiveNativeTransform(out var liveMatrix) ||
            !liveMatrix.TryInvert(out var inverse))
        {
            // Identity (or singular — nothing sensible to draw): the historical path,
            // untouched. UV offset = element position relative to the capture origin.
            if (paintInsetLayer is { } inset)
                PaintCssShadowLayerCore(effect, inset, x, y, w, h,
                    Jalium.UI.Media.Matrix.Identity, 1.0,
                    ellipticalContour, insetContour);
            else
                ApplyElementEffectCore(effect, x, y, w, h,
                    x - captureOriginX, y - captureOriginY,
                    Jalium.UI.Media.Matrix.Identity, 1.0,
                    cornerTL, cornerTR, cornerBR, cornerBL, ellipticalContour, insetContour,
                    textShadowOnly: textShadowOnly);
            return;
        }

        var elementRect = TransformRectAabb(new Rect(x, y, w, h),
            liveMatrix.M11, liveMatrix.M12, liveMatrix.M21, liveMatrix.M22,
            liveMatrix.OffsetX, liveMatrix.OffsetY);
        GetTransformScales(liveMatrix, out var scaleX, out var scaleY, out var scale);

        // Screen-space capture origin: what BeginEffectCapture recorded for this scope.
        // A frame that was NOT recorded under a transform (unbalanced push between Begin
        // and Apply — never the case for Visual/PushEffect) degrades to mapping the
        // untransformed origin through the same snap, so the composite still lands on
        // the element instead of drawing from a stale field.
        var frame = _lastEndedEffectCapture;
        double captureScreenX, captureScreenY;
        if (paintInsetLayer is not null)
        {
            // Direct CSS shadow layers draw during the current capture and do
            // not sample the previously ended capture's UV origin.
            captureScreenX = elementRect.X;
            captureScreenY = elementRect.Y;
        }
        else if (frame.Transformed)
        {
            captureScreenX = frame.ScreenX;
            captureScreenY = frame.ScreenY;
        }
        else
        {
            var mappedOrigin = ComputeScreenEffectCaptureRect(
                new Rect(captureOriginX, captureOriginY, 0, 0), liveMatrix,
                _renderTarget.DpiScaleX, _renderTarget.DpiScaleY);
            captureScreenX = mappedOrigin.X;
            captureScreenY = mappedOrigin.Y;
        }

        var inv = _effectInverseMatrixScratch;
        inv[0] = (float)inverse.M11; inv[1] = (float)inverse.M12;
        inv[2] = (float)inverse.M21; inv[3] = (float)inverse.M22;
        inv[4] = (float)inverse.OffsetX; inv[5] = (float)inverse.OffsetY;

        // Native's compose is new_top = old_top * incoming, so pushing the inverse of
        // the mirrored matrix leaves native at identity (D3D12) / the DPI root only
        // (Vulkan): the screen-space geometry below goes straight onto the surface.
        _renderTarget.PushTransform(inv);
        try
        {
            NativeEllipticalClip TransformContour(NativeEllipticalClip sourceContour)
            {
                var sourceRect = new Rect(sourceContour.X, sourceContour.Y,
                    sourceContour.Width, sourceContour.Height);
                var screenRect = TransformRectAabb(sourceRect,
                    liveMatrix.M11, liveMatrix.M12, liveMatrix.M21, liveMatrix.M22,
                    liveMatrix.OffsetX, liveMatrix.OffsetY);
                var transformedRadii = new Jalium.UI.Styling.CssUsedBorderRadii(
                    new(sourceContour.TopLeftX * scaleX, sourceContour.TopLeftY * scaleY),
                    new(sourceContour.TopRightX * scaleX, sourceContour.TopRightY * scaleY),
                    new(sourceContour.BottomRightX * scaleX, sourceContour.BottomRightY * scaleY),
                    new(sourceContour.BottomLeftX * scaleX, sourceContour.BottomLeftY * scaleY));
                return new NativeEllipticalClip(screenRect, transformedRadii, ClipEdges.All);
            }
            var transformedContour = ellipticalContour is { } outer
                ? TransformContour(outer) : (NativeEllipticalClip?)null;
            var transformedInset = insetContour is { } inner
                ? TransformContour(inner) : (NativeEllipticalClip?)null;
            if (paintInsetLayer is { } inset)
                PaintCssShadowLayerCore(effect, inset,
                    (float)elementRect.X, (float)elementRect.Y,
                    (float)elementRect.Width, (float)elementRect.Height,
                    liveMatrix, scale, transformedContour, transformedInset);
            else
                ApplyElementEffectCore(effect,
                    (float)elementRect.X, (float)elementRect.Y,
                    (float)elementRect.Width, (float)elementRect.Height,
                    (float)(elementRect.X - captureScreenX), (float)(elementRect.Y - captureScreenY),
                    liveMatrix, scale,
                    (float)(cornerTL * scale), (float)(cornerTR * scale),
                    (float)(cornerBR * scale), (float)(cornerBL * scale),
                    transformedContour, transformedInset,
                    textShadowOnly: textShadowOnly);
        }
        finally
        {
            _renderTarget.PopTransform();
        }
    }

    /// <summary>
    /// Paints CSS shadow geometry into the active filter capture. The live
    /// <paramref name="space"/> maps shadow offsets; <paramref name="scale"/>
    /// maps blur and spread lengths. The caller has already compensated the
    /// native transform and resolved both border and padding contours.
    /// </summary>
    private void PaintCssShadowLayerCore(IEffect shadows, bool inset,
        float x, float y, float w, float h,
        Jalium.UI.Media.Matrix space, double scale,
        NativeEllipticalClip? outerContour, NativeEllipticalClip? insetContour)
    {
        var outer = outerContour ?? new NativeEllipticalClip(new Rect(x, y, w, h),
            new Jalium.UI.Styling.CssUsedBorderRadii(default, default, default, default),
            ClipEdges.All);
        var inner = insetContour ?? outer;

        void Paint(IEffect child)
        {
            if (!inset && child is Media.Effects.DropShadowEffect drop)
            {
                var color = drop.Color;
                MapEffectVector(space, drop.OffsetX, drop.OffsetY, out var offX, out var offY);
                var painted = _renderTarget.TryPaintCssOuterShadowLayerElliptical(
                    x, y, w, h,
                    NativeGaussianBlurRadius(drop, drop.BlurRadius, scale, softwareAnalytic: true),
                    (float)offX, (float)offY,
                    color.R / 255f, color.G / 255f, color.B / 255f,
                    (color.A / 255f) * (float)drop.Opacity,
                    outer, outer.Outset((float)(drop.SpreadRadius * scale)));
                if (!painted)
                    Jalium.UI.Styling.CssDiagnostics.Report("box-shadow",
                        Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                        typeof(RenderTargetDrawingContext),
                        "this native backend cannot paint a CSS outer-shadow layer inside a filter capture");
            }
            else if (inset && child is Media.Effects.InnerShadowEffect innerShadow)
            {
                var color = innerShadow.Color;
                MapEffectVector(space, innerShadow.OffsetX, innerShadow.OffsetY,
                    out var offX, out var offY);
                var painted = _renderTarget.TryPaintCssInnerShadowLayerElliptical(
                    x, y, w, h,
                    NativeGaussianBlurRadius(innerShadow, innerShadow.BlurRadius, scale,
                        softwareAnalytic: true),
                    (float)offX, (float)offY,
                    (float)(innerShadow.SpreadRadius * scale),
                    color.R / 255f, color.G / 255f, color.B / 255f,
                    (color.A / 255f) * (float)innerShadow.Opacity, inner);
                if (!painted)
                    Jalium.UI.Styling.CssDiagnostics.Report("box-shadow",
                        Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                        typeof(RenderTargetDrawingContext),
                        "this native backend cannot paint a CSS inner-shadow layer inside a filter capture");
            }
        }

        if (shadows is Media.Effects.EffectGroup group && group.CssShadowsFrontToBack)
        {
            var children = group.ActiveEffects;
            for (var i = children.Count - 1; i >= 0; i--)
                Paint(children[i]);
        }
        else
        {
            Paint(shadows);
        }
    }

    private float NativeGaussianBlurRadius(Media.Effects.Effect effect, double blurRadius,
        double scale, bool softwareAnalytic)
    {
        var sigma = effect.CssGaussianSigma;
        if (!double.IsFinite(sigma)) return (float)(blurRadius * scale);

        // GPU Gaussian kernels and analytic shadows use sigma=radius/3.
        // The software alpha-mask path uses three box passes with sigma≈radius/2.
        var divisor = _renderTarget.Backend switch
        {
            RenderBackend.Software when !softwareAnalytic => 2.0,
            RenderBackend.Software or RenderBackend.D3D12 or RenderBackend.Vulkan => 3.0,
            _ => 0.0,
        };
        return (float)((divisor == 0 ? blurRadius : sigma * divisor) * scale);
    }

    private bool TryDrawCssTextShadowList(IEffect effect,
        float x, float y, float w, float h, float uvOffX, float uvOffY,
        Jalium.UI.Media.Matrix space, double scale, bool compositeSource)
    {
        var group = effect as Media.Effects.EffectGroup;
        if (group is not null && (!group.CssShadowsFrontToBack || group.CssBoxShadowLayer ||
            group.ActiveEffects.Any(static child =>
                child is not Media.Effects.DropShadowEffect { CssUsesAlphaMask: true })))
            return false;
        if (group is null &&
            effect is not Media.Effects.DropShadowEffect { CssUsesAlphaMask: true })
            return false;

        var count = group?.ActiveEffects.Count ?? 1;
        if (count == 0) return false;
        var layers = new float[count * 7];
        for (var i = 0; i < count; i++)
        {
            var shadow = group is null
                ? (Media.Effects.DropShadowEffect)effect
                : (Media.Effects.DropShadowEffect)group.ActiveEffects[i];
            var color = shadow.Color;
            MapEffectVector(space, shadow.OffsetX, shadow.OffsetY,
                out var offsetX, out var offsetY);
            var layer = i * 7;
            layers[layer] = NativeGaussianBlurRadius(shadow,
                shadow.BlurRadius, scale, softwareAnalytic: false);
            layers[layer + 1] = (float)offsetX;
            layers[layer + 2] = (float)offsetY;
            layers[layer + 3] = color.R / 255f;
            layers[layer + 4] = color.G / 255f;
            layers[layer + 5] = color.B / 255f;
            layers[layer + 6] = (color.A / 255f) * (float)shadow.Opacity;
        }
        var capture = _lastEndedEffectCapture;
        var captureX = capture.ScreenWidth > 0 ? (float)capture.ScreenX : x - uvOffX;
        var captureY = capture.ScreenHeight > 0 ? (float)capture.ScreenY : y - uvOffY;
        var captureW = capture.ScreenWidth > 0 ? (float)capture.ScreenWidth : w;
        var captureH = capture.ScreenHeight > 0 ? (float)capture.ScreenHeight : h;
        return _renderTarget.TryDrawCssTextShadows(x, y, w, h,
            captureX, captureY, captureW, captureH,
            layers, (uint)count, compositeSource);
    }

    private void ApplyElementEffectCore(IEffect effect, float x, float y, float w, float h,
        float uvOffX, float uvOffY,
        Jalium.UI.Media.Matrix space, double scale,
        float cornerTL, float cornerTR, float cornerBR, float cornerBL,
        NativeEllipticalClip? ellipticalContour = null,
        NativeEllipticalClip? insetContour = null,
        bool skipInsetContentComposite = false, bool textShadowOnly = false)
    {
        if (!_effectApplicationPath.Add(effect)) return;

        try
        {

        if (textShadowOnly)
        {
            if (!TryDrawCssTextShadowList(effect, x, y, w, h,
                    uvOffX, uvOffY, space, scale, compositeSource: false))
                Jalium.UI.Styling.CssDiagnostics.Report("text-shadow",
                    Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                    typeof(RenderTargetDrawingContext),
                    "this native backend cannot paint CSS inline text shadows");
            return;
        }

        if (effect is Media.Effects.BlurEffect blur)
        {
            if (blur.Radius > 0)
            {
                var nativeRadius = NativeGaussianBlurRadius(blur, blur.Radius, scale,
                    softwareAnalytic: false);
                if (double.IsFinite(blur.CssGaussianSigma))
                {
                    // CSS filter blur paints the whole Gaussian apron. The
                    // captured source is already isolated and padded; draw its
                    // full rect without clipping the result to the element.
                    var capture = _lastEndedEffectCapture;
                    var captureX = capture.ScreenWidth > 0 ? (float)capture.ScreenX : x - uvOffX;
                    var captureY = capture.ScreenHeight > 0 ? (float)capture.ScreenY : y - uvOffY;
                    var captureW = capture.ScreenWidth > 0 ? (float)capture.ScreenWidth : w;
                    var captureH = capture.ScreenHeight > 0 ? (float)capture.ScreenHeight : h;
                    _renderTarget.DrawBlurEffect(captureX, captureY, captureW, captureH,
                        nativeRadius, 0, 0);
                    return;
                }
                // Blur content should be clipped to element's rounded corners.
                // x,y already contain the element's screen position (= Offset).
                bool hasCorners = cornerTL > 0 || cornerTR > 0 || cornerBR > 0 || cornerBL > 0;
                if (hasCorners)
                {
                    float maxR = Math.Max(Math.Max(cornerTL, cornerTR), Math.Max(cornerBR, cornerBL));
                    _renderTarget.PushRoundedRectClip(x, y, w, h, maxR, maxR);
                }
                if (blur.KernelType != Media.Effects.KernelType.Box ||
                    !_renderTarget.TryDrawBlurEffectWithKernel(x, y, w, h, nativeRadius, 1, uvOffX, uvOffY))
                    _renderTarget.DrawBlurEffect(x, y, w, h, nativeRadius, uvOffX, uvOffY);
                if (hasCorners)
                {
                    _renderTarget.PopClip();
                }
            }
        }
        else if (effect is Media.Effects.ElementBlurEffect elementBlur)
        {
            if (elementBlur.Radius > 0)
            {
                var radius = (float)(elementBlur.Radius * scale);
                if (elementBlur.KernelType != Media.Effects.KernelType.Box ||
                    !_renderTarget.TryDrawBlurEffectWithKernel(x, y, w, h, radius, 1, uvOffX, uvOffY))
                    _renderTarget.DrawBlurEffect(x, y, w, h, radius, uvOffX, uvOffY);
            }
        }
        else if (effect is Media.Effects.DropShadowEffect shadow)
        {
            var color = shadow.Color;
            var effectiveAlpha = (color.A / 255f) * (float)shadow.Opacity;
            MapEffectVector(space, shadow.OffsetX, shadow.OffsetY, out var offsetX, out var offsetY);
            var regularBlurRadius = NativeGaussianBlurRadius(shadow, shadow.BlurRadius, scale,
                softwareAnalytic: false);
            if (shadow.CssUsesAlphaMask)
            {
                var capture = _lastEndedEffectCapture;
                var captureX = capture.ScreenWidth > 0 ? (float)capture.ScreenX : x - uvOffX;
                var captureY = capture.ScreenHeight > 0 ? (float)capture.ScreenY : y - uvOffY;
                var captureW = capture.ScreenWidth > 0 ? (float)capture.ScreenWidth : w;
                var captureH = capture.ScreenHeight > 0 ? (float)capture.ScreenHeight : h;
                if (_renderTarget.TryDrawFilterDropShadowEffect(
                    x, y, w, h, captureX, captureY, captureW, captureH,
                    regularBlurRadius, (float)offsetX, (float)offsetY,
                    color.R / 255f, color.G / 255f, color.B / 255f, effectiveAlpha))
                    return;
                Jalium.UI.Styling.CssDiagnostics.Report("filter",
                    Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                    typeof(RenderTargetDrawingContext),
                    "this native backend does not implement alpha-mask drop-shadow()");
            }
            var usedEllipticalPath = false;
            var cssBoxShadow = shadow.CssBoxShadowLayer;
            if (shadow.SpreadRadius != 0 || cssBoxShadow)
            {
                var contour = ellipticalContour ?? new NativeEllipticalClip(
                    new Rect(x, y, w, h),
                    new Jalium.UI.Styling.CssUsedBorderRadii(
                        new(cornerTL, cornerTL), new(cornerTR, cornerTR),
                        new(cornerBR, cornerBR), new(cornerBL, cornerBL)), ClipEdges.All);
                var spreadContour = contour.Outset((float)(shadow.SpreadRadius * scale));
                var nativeBlur = NativeGaussianBlurRadius(shadow, shadow.BlurRadius, scale,
                    softwareAnalytic: true);
                if (cssBoxShadow)
                {
                    usedEllipticalPath = _renderTarget.TryDrawCssBoxShadowEffectElliptical(
                        x, y, w, h, nativeBlur,
                        (float)offsetX, (float)offsetY,
                        color.R / 255f, color.G / 255f, color.B / 255f,
                        effectiveAlpha, uvOffX, uvOffY, contour, spreadContour);
                    if (!usedEllipticalPath)
                        Jalium.UI.Styling.CssDiagnostics.Report("box-shadow",
                            Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                            typeof(RenderTargetDrawingContext),
                            "this native backend does not exclude the CSS outer-shadow interior");
                }
                if (!usedEllipticalPath)
                    usedEllipticalPath = _renderTarget.TryDrawDropShadowEffectSpreadElliptical(
                        x, y, w, h, nativeBlur,
                        (float)offsetX, (float)offsetY,
                        color.R / 255f, color.G / 255f, color.B / 255f,
                        effectiveAlpha, uvOffX, uvOffY, spreadContour);
                if (!usedEllipticalPath)
                    Jalium.UI.Styling.CssDiagnostics.Report("box-shadow",
                        Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                        typeof(RenderTargetDrawingContext),
                        "this native backend does not implement the CSS outer-shadow contour and spread");
            }
            if (!usedEllipticalPath && ellipticalContour is { } originalContour)
                usedEllipticalPath = _renderTarget.TryDrawDropShadowEffectElliptical(
                    x, y, w, h, regularBlurRadius,
                    (float)offsetX, (float)offsetY,
                    color.R / 255f, color.G / 255f, color.B / 255f,
                    effectiveAlpha, uvOffX, uvOffY, originalContour);
            if (!usedEllipticalPath)
            {
                if (ellipticalContour is not null)
                    Jalium.UI.Styling.CssDiagnostics.Report("box-shadow",
                        Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                        typeof(RenderTargetDrawingContext),
                        "this native backend does not implement two-axis drop-shadow corners");
                _renderTarget.DrawDropShadowEffect(x, y, w, h,
                    regularBlurRadius,
                    (float)offsetX,
                    (float)offsetY,
                    color.R / 255f, color.G / 255f, color.B / 255f,
                    effectiveAlpha,
                    uvOffX, uvOffY,
                    cornerTL, cornerTR, cornerBR, cornerBL);
            }
        }
        else if (effect is Media.Effects.OuterGlowEffect glow)
        {
            var color = glow.GlowColor;
            var effectiveAlpha = (color.A / 255f) * (float)glow.Opacity;
            _renderTarget.DrawOuterGlowEffect(x, y, w, h,
                (float)(glow.EffectiveBlurRadius * scale),
                color.R / 255f, color.G / 255f, color.B / 255f,
                effectiveAlpha, (float)glow.Intensity,
                uvOffX, uvOffY,
                cornerTL, cornerTR, cornerBR, cornerBL);
        }
        else if (effect is Media.Effects.InnerShadowEffect innerShadow)
        {
            var color = innerShadow.Color;
            var effectiveAlpha = (color.A / 255f) * (float)innerShadow.Opacity;
            MapEffectVector(space, innerShadow.OffsetX, innerShadow.OffsetY, out var offsetX, out var offsetY);
            var contour = insetContour ?? ellipticalContour ?? new NativeEllipticalClip(
                new Rect(x, y, w, h),
                new Jalium.UI.Styling.CssUsedBorderRadii(
                    new(cornerTL, cornerTL), new(cornerTR, cornerTR),
                    new(cornerBR, cornerBR), new(cornerBL, cornerBL)), ClipEdges.All);
            var nativeBlurRadius = NativeGaussianBlurRadius(innerShadow,
                innerShadow.BlurRadius, scale, softwareAnalytic: true);
            var usedEllipticalPath = skipInsetContentComposite
                ? _renderTarget.TryDrawInnerShadowLayerElliptical(
                    x, y, w, h, nativeBlurRadius,
                    (float)offsetX, (float)offsetY,
                    (float)(innerShadow.SpreadRadius * scale),
                    color.R / 255f, color.G / 255f, color.B / 255f,
                    effectiveAlpha, uvOffX, uvOffY, contour)
                : _renderTarget.TryDrawInnerShadowEffectElliptical(
                    x, y, w, h, nativeBlurRadius,
                    (float)offsetX, (float)offsetY,
                    (float)(innerShadow.SpreadRadius * scale),
                    color.R / 255f, color.G / 255f, color.B / 255f,
                    effectiveAlpha, uvOffX, uvOffY, contour);
            if (!usedEllipticalPath)
            {
                if (skipInsetContentComposite)
                    Jalium.UI.Styling.CssDiagnostics.Report("box-shadow",
                        Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                        typeof(RenderTargetDrawingContext),
                        "this native backend does not preserve earlier inset-shadow layers");
                if (ellipticalContour is not null || innerShadow.SpreadRadius != 0)
                    Jalium.UI.Styling.CssDiagnostics.Report("box-shadow",
                        Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                        typeof(RenderTargetDrawingContext),
                        "this native backend does not implement two-axis inset-shadow corners and spread");
                _renderTarget.DrawInnerShadowEffect(x, y, w, h,
                    (float)(innerShadow.BlurRadius * scale),
                    (float)offsetX,
                    (float)offsetY,
                    color.R / 255f, color.G / 255f, color.B / 255f,
                    effectiveAlpha,
                    uvOffX, uvOffY,
                    cornerTL, cornerTR, cornerBR, cornerBL);
            }
        }
        else if (effect is Media.Effects.EmbossEffect emboss)
        {
            MapEffectVector(space, emboss.LightDirectionX, emboss.LightDirectionY, out var lightX, out var lightY);
            _renderTarget.DrawEmbossEffect(x, y, w, h,
                (float)emboss.Amount,
                (float)lightX,
                (float)lightY,
                (float)(emboss.Relief * scale));
        }
        else if (effect is Media.Effects.CssColorMatrixChainEffect matrixChain)
        {
            var matrices = matrixChain.Matrices;
            var packed = new float[matrices.Length * 20];
            for (var i = 0; i < matrices.Length; i++)
            {
                var m = matrices[i];
                var j = i * 20;
                packed[j + 0] = m.M11; packed[j + 1] = m.M12; packed[j + 2] = m.M13; packed[j + 3] = m.M14;
                packed[j + 4] = m.M21; packed[j + 5] = m.M22; packed[j + 6] = m.M23; packed[j + 7] = m.M24;
                packed[j + 8] = m.M31; packed[j + 9] = m.M32; packed[j + 10] = m.M33; packed[j + 11] = m.M34;
                packed[j + 12] = m.M41; packed[j + 13] = m.M42; packed[j + 14] = m.M43; packed[j + 15] = m.M44;
                packed[j + 16] = m.M15; packed[j + 17] = m.M25; packed[j + 18] = m.M35; packed[j + 19] = m.M45;
            }
            if (!_renderTarget.TryDrawColorMatrixChainEffect(x, y, w, h,
                    packed, (uint)matrices.Length))
            {
                Jalium.UI.Styling.CssDiagnostics.Report("filter",
                    Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                    typeof(RenderTargetDrawingContext),
                    "this native backend does not implement per-stage color-matrix clipping");
                var fused = Media.Effects.ColorMatrix.Identity;
                foreach (var matrix in matrices)
                    fused = Media.Effects.ColorMatrix.Multiply(matrix, fused);
                ApplyElementEffectCore(new Media.Effects.ColorMatrixEffect(fused),
                    x, y, w, h, uvOffX, uvOffY, space, scale,
                    cornerTL, cornerTR, cornerBR, cornerBL, ellipticalContour, insetContour);
            }
        }
        else if (effect is Media.Effects.ColorMatrixEffect colorMatrix)
        {
            var m = colorMatrix.Matrix;
            Span<float> matrixData = stackalloc float[20];
            matrixData[0] = m.M11; matrixData[1] = m.M12; matrixData[2] = m.M13; matrixData[3] = m.M14; matrixData[4] = m.M15;
            matrixData[5] = m.M21; matrixData[6] = m.M22; matrixData[7] = m.M23; matrixData[8] = m.M24; matrixData[9] = m.M25;
            matrixData[10] = m.M31; matrixData[11] = m.M32; matrixData[12] = m.M33; matrixData[13] = m.M34; matrixData[14] = m.M35;
            matrixData[15] = m.M41; matrixData[16] = m.M42; matrixData[17] = m.M43; matrixData[18] = m.M44; matrixData[19] = m.M45;
            _renderTarget.DrawColorMatrixEffect(x, y, w, h, matrixData);
        }
        else if (effect is Media.Effects.ShaderEffect shaderEffect)
        {
            var pixelShader = shaderEffect.PixelShaderForRendering;
            var sourceHlsl = pixelShader?.SourceHlsl;
            if (!string.IsNullOrEmpty(sourceHlsl))
            {
                // Cross-backend path: HLSL source compiled at runtime. Required
                // for Vulkan and Metal (DirectX bytecode is not portable);
                // D3D12 also honours it via D3DCompile.
                _renderTarget.DrawShaderEffectFromSource(x, y, w, h,
                    sourceHlsl,
                    shaderEffect.BuildConstantBuffer());
                pixelShader?.ReportRenderResult(_renderTarget.LastShaderEffectSucceeded);
            }
            else
            {
                var shaderBytecode = pixelShader?.ShaderBytecode;
                if (shaderBytecode is { Length: > 0 })
                {
                    _renderTarget.DrawShaderEffect(x, y, w, h,
                        shaderBytecode,
                        shaderEffect.BuildConstantBuffer());
                    pixelShader?.ReportRenderResult(_renderTarget.LastShaderEffectSucceeded);
                }
                else
                {
                    _renderTarget.DrawBlurEffect(x, y, w, h, 0f, uvOffX, uvOffY);
                }
            }
        }
        else if (effect is Media.Effects.EffectGroup group)
        {
            // A group must never silently discard all but its first child. Each
            // supported child receives the same isolated capture; later CSS
            // inset layers draw without compositing it again. Other groups
            // retain child order.
            // Preserve the original capture origin and corner
            // radii; resetting them to zero shifts sampling for padded effects and
            // was enough to make grouped shadows/glows disappear. The arguments are
            // already in native's drawing space — recurse into the core, not the
            // public entry, so the transform compensation is not applied twice.
            var activeEffects = group.ActiveEffects;
            if (group.CssShadowsFrontToBack && !group.CssBoxShadowLayer &&
                activeEffects.Count > 1 && activeEffects.All(static child =>
                    child is Media.Effects.DropShadowEffect { CssUsesAlphaMask: true }))
            {
                // Native paints the authored list back-to-front from one alpha
                // capture and composites the original text exactly once.
                if (!TryDrawCssTextShadowList(group, x, y, w, h,
                        uvOffX, uvOffY, space, scale, compositeSource: true))
                {
                    Jalium.UI.Styling.CssDiagnostics.Report("text-shadow",
                        Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                        typeof(RenderTargetDrawingContext),
                        "this native backend cannot paint a CSS text-shadow list");
                    _renderTarget.DrawBlurEffect(x, y, w, h, 0, uvOffX, uvOffY);
                }
                return;
            }
            if (group.CssShadowsFrontToBack)
            {
                // Outer shadows sit below the element background; inset
                // shadows sit above it. Reverse the authored order separately
                // within each paint layer.
                for (var i = activeEffects.Count - 1; i >= 0; i--)
                    if (activeEffects[i] is Media.Effects.DropShadowEffect outer)
                        ApplyElementEffectCore(outer, x, y, w, h, uvOffX, uvOffY,
                            space, scale, cornerTL, cornerTR, cornerBR, cornerBL,
                            ellipticalContour, insetContour);
                var paintedInset = false;
                for (var i = activeEffects.Count - 1; i >= 0; i--)
                    if (activeEffects[i] is Media.Effects.InnerShadowEffect inner)
                    {
                        ApplyElementEffectCore(inner, x, y, w, h, uvOffX, uvOffY,
                            space, scale, cornerTL, cornerTR, cornerBR, cornerBL,
                            ellipticalContour, insetContour,
                            skipInsetContentComposite: paintedInset);
                        paintedInset = true;
                    }
            }
            else
            {
                foreach (var child in activeEffects)
                    ApplyElementEffectCore(child, x, y, w, h, uvOffX, uvOffY,
                        space, scale, cornerTL, cornerTR, cornerBR, cornerBL,
                        ellipticalContour, insetContour);
            }
        }
        else
        {
            // Unknown/custom Effect subclasses must degrade to an unmodified
            // composite. The element has already been redirected offscreen; doing
            // nothing here would make otherwise valid custom effects erase it.
            _renderTarget.DrawBlurEffect(x, y, w, h, 0f, uvOffX, uvOffY);
        }
        }
        finally
        {
            _effectApplicationPath.Remove(effect);
        }
    }

    /// <summary>
    /// Maps an effect offset VECTOR (no translation) through the linear part of
    /// <paramref name="space"/> — WPF row-vector convention, the same one
    /// <see cref="TransformRectAabb"/> uses.
    /// </summary>
    private static void MapEffectVector(Jalium.UI.Media.Matrix space, double vx, double vy,
        out double outX, out double outY)
    {
        outX = vx * space.M11 + vy * space.M21;
        outY = vx * space.M12 + vy * space.M22;
    }

    /// <inheritdoc />
    public override void Close()
    {
        if (_closed) return;
        _closed = true;
        ImageSource.GpuCacheEvictionRequested -= _gpuEvictionHandler;
        ImageSource.RasterChanged -= _rasterChangedHandler;
        foreach (var source in _imageMaskSources.Values)
        {
            if (_vectorDrawingCache.TryGetValue(source.Image, out var raster)) DropVectorRaster(source.Image, raster);
            source.Dispose();
        }
        _imageMaskSources.Clear();

        // Nothing will drain the queue once this context stops getting frames, and every entry in
        // it is a strong reference to an application bitmap, so release them here. A raise that was
        // already in flight when the delegates came off can still add one afterwards; harmless, and
        // it is why QueueCacheEviction re-checks _closed under the same lock.
        lock (_pendingCacheEvictionLock)
        {
            _pendingCacheEvictions.Clear();
            _hasPendingCacheEvictions = false;
        }
        // Note: Don't dispose cached resources here - they may be reused
    }

    /// <summary>
    /// Number of GPU textures this context currently holds. Test seam for the eviction-threading
    /// contract: whether a queued eviction has been applied yet is not otherwise observable from
    /// outside, and that timing is the whole property under test.
    /// </summary>
    internal int CachedBitmapCount => _bitmapCache.Count;

    /// <summary>
    /// Vector rasterizations this context currently holds. Test seam for the same reason
    /// <see cref="CachedBitmapCount"/> is one: whether a cache-clearing call reached this
    /// dictionary is not observable from outside, and it did not for either of them.
    /// </summary>
    internal int CachedVectorDrawingCount => _vectorDrawingCache.Count;

    /// <summary>
    /// Clears all cached resources.
    /// </summary>
    public void ClearCache()
    {
        foreach (var brush in _brushCache.Values)
        {
            brush.Dispose();
        }
        _brushCache.Clear();

        foreach (var format in _textFormatCache.Values)
        {
            format.Dispose();
        }
        _textFormatCache.Clear();

        foreach (var entry in _bitmapCache.Values)
        {
            entry.Bitmap.Dispose();
        }
        _bitmapCache.Clear();
        _bitmapCacheBytes = 0;
        ClearVectorDrawingCache();
    }

    /// <summary>
    /// Clears only cached bitmaps. Useful during window teardown to quickly release
    /// large image resources while avoiding text/brush teardown order issues.
    /// </summary>
    public void ClearBitmapCache()
    {
        foreach (var entry in _bitmapCache.Values)
        {
            entry.Bitmap.Dispose();
        }

        _bitmapCache.Clear();
        _bitmapCacheBytes = 0;
        ClearVectorDrawingCache();
    }

    /// <summary>
    /// Drops every cached vector rasterization.
    /// </summary>
    /// <remarks>
    /// Belongs with the bitmap cache in both callers above and was missing from both. Each entry
    /// holds a full-size <see cref="BitmapImage"/> raster — the thing a teardown or a low-memory
    /// purge is trying to release — and, once the uploads it depended on have been disposed, an
    /// entry that survives is a strong reference to pixels nothing is drawing. Correctness rests on
    /// the same argument as the eviction path: the raster is reproducible, so dropping it can only
    /// cost one re-rasterization on the next frame that needs it. Neither caller runs per frame
    /// (window/popup teardown, render-thread handover, and the low-memory notification), so that
    /// cost is not on any hot path.
    /// </remarks>
    private void ClearVectorDrawingCache()
    {
        _vectorDrawingCache.Clear();
        foreach (var source in _imageMaskSources.Values) source.Dispose();
        _imageMaskSources.Clear();
    }

    /// <summary>
    /// Trims caches if they exceed their maximum size.
    /// Call this after each frame to prevent memory from growing unbounded.
    /// </summary>
    public void TrimCacheIfNeeded()
    {
        if (_brushCache.Count > MaxBrushCacheSize)
        {
            // LRU eviction: remove the least recently used half
            var toRemove = _brushCache
                .OrderBy(static kvp => kvp.Value.LastAccessSequence)
                .Take(_brushCache.Count / 2)
                .ToList();
            foreach (var kvp in toRemove)
            {
                kvp.Value.Dispose();
                _brushCache.Remove(kvp.Key);
            }
        }

        if (_textFormatCache.Count > MaxTextFormatCacheSize)
        {
            // LRU eviction: remove least recently used half
            var toRemove = _textFormatCache
                .OrderBy(static kvp => kvp.Value.LastAccessSequence)
                .Take(_textFormatCache.Count / 2)
                .ToList();
            foreach (var kvp in toRemove)
            {
                kvp.Value.Dispose();
                _textFormatCache.Remove(kvp.Key);
            }
        }

        TrimBitmapCacheIfNeeded();
    }

    private NativeBrush? GetNativeStrokeBrush(Pen pen, float bx, float by, float bw, float bh)
    {
        if (pen.Brush is not { } brush) return null;
        var bounds = GradientPaintCoordinates.StrokeBounds(brush, new Rect(bx, by, bw, bh), pen.Thickness);
        return GetNativeBrush(brush, (float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height);
    }

    private NativeBrush? GetNativeBrush(Brush brush)
        => GetNativeBrush(brush, 0, 0, 0, 0);

    private NativeBrush? GetNativeBrush(Brush brush, float bx, float by, float bw, float bh)
    {
        if (brush == null) return null;

        if (brush.CssImageLayout is { } cssLayout &&
            bw > 0 && bh > 0)
        {
            if (Jalium.UI.Styling.CssImageLayout.ResolveBrush(brush, bw, bh) is not { } resolved) return null;
            brush = resolved;
        }

        if (brush is SolidColorBrush solidBrush)
        {
            return GetSolidNativeBrush(solidBrush.Color, Math.Clamp(solidBrush.Opacity, 0.0, 1.0));
        }

        if (brush is LinearGradientBrush linear)
        {
            long contentHash = linear.ComputeContentHash();
            long boundsKey =
                ComputeGradientPaintBoundsKey(bx, by, bw, bh);
            var cacheKey = new BrushCacheKey(brush, boundsKey);
            if (_brushCache.TryGetValue(cacheKey, out var cachedLinear) &&
                cachedLinear.CachedGradientContentHash == contentHash &&
                cachedLinear.CachedBoundsKey == boundsKey)
            {
                cachedLinear.LastAccessSequence = ++_brushCacheSequence;
                return cachedLinear;
            }
            return CreateNativeLinearGradient(linear, bx, by, bw, bh);
        }

        if (brush is RadialGradientBrush radial)
        {
            long contentHash = radial.ComputeContentHash();
            long boundsKey =
                ComputeGradientPaintBoundsKey(bx, by, bw, bh);
            var cacheKey = new BrushCacheKey(brush, boundsKey);
            if (_brushCache.TryGetValue(cacheKey, out var cachedRadial) &&
                cachedRadial.CachedGradientContentHash == contentHash &&
                cachedRadial.CachedBoundsKey == boundsKey)
            {
                cachedRadial.LastAccessSequence = ++_brushCacheSequence;
                return cachedRadial;
            }
            return CreateNativeRadialGradient(radial, bx, by, bw, bh);
        }

        if (brush is ImageBrush imageBrush)
        {
            // The ordinary solid, dashed and segment-filtered stroke routes
            // paint the image through a path mask before reaching this method.
            // Keep a visible fallback for any remaining unsupported caller.
            return GetImageBrushStrokeFallback(imageBrush);
        }

        return null;
    }

    internal void FillOpaqueBackground(Rect rect, Color color)
    {
        // The window has already applied its damage clip in surface coordinates.
        _renderTarget.FillRectangle((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height,
            GetSolidNativeBrush(color, 1.0));
    }

    private NativeBrush GetSolidNativeBrush(Color color, double opacity)
    {
        float alpha = EffectiveBrushAlpha(color.A, opacity);
        // Cache the values sent to native so equivalent managed brushes share resources.
        var cacheKey = new BrushCacheKey(color, alpha);
        if (_brushCache.TryGetValue(cacheKey, out var cached))
        {
            cached.LastAccessSequence = ++_brushCacheSequence;
            return cached;
        }

        // Pass sRGB values to native: D2D expects sRGB, and the direct D3D12
        // path converts to linear internally (SRGB RTV handles gamma).
        var brush = _context.CreateSolidBrush(color.R / 255f, color.G / 255f, color.B / 255f, alpha);
        brush.CachedColor = color;
        brush.CachedOpacity = opacity;
        brush.LastAccessSequence = ++_brushCacheSequence;
        _brushCache[cacheKey] = brush;
        return brush;
    }

    /// <summary>
    /// Returns a <see cref="NativeBrush"/> approximating the average color of
    /// <paramref name="imageBrush"/>'s source for callers that cannot use a
    /// path mask.
    /// </summary>
    /// <remarks>
    /// Cached on the brush instance and invalidated when the underlying
    /// <see cref="ImageSource"/> reference changes — a single ImageBrush whose
    /// source is reassigned (e.g. for a sprite swap) re-samples on the next
    /// stroke, while a shared brush keeps reusing the cached native solid.
    /// </remarks>
    private NativeBrush? GetImageBrushStrokeFallback(ImageBrush imageBrush)
    {
        var cacheKey = new BrushCacheKey(imageBrush, 0);
        if (_brushCache.TryGetValue(cacheKey, out var cached))
        {
            // CachedSourceRef tracks the ImageSource the brush was sampled from.
            // When the brush points at a different source, drop the stale entry
            // and re-sample below; otherwise reuse the existing native solid.
            if (ReferenceEquals(cached.CachedImageSource, imageBrush.ImageSource))
            {
                cached.LastAccessSequence = ++_brushCacheSequence;
                return cached;
            }
            cached.Dispose();
            _brushCache.Remove(cacheKey);
        }

        var color = SampleAverageColor(imageBrush.ImageSource) ?? Color.FromArgb(0, 0, 0, 0);
        if (color.A == 0)
        {
            return null;
        }

        var alpha = color.A / 255f * (float)imageBrush.Opacity;
        var nb = _context.CreateSolidBrush(color.R / 255f, color.G / 255f, color.B / 255f, alpha);
        nb.CachedColor = Color.FromArgb((byte)(alpha * 255f), color.R, color.G, color.B);
        nb.CachedImageSource = imageBrush.ImageSource;
        nb.LastAccessSequence = ++_brushCacheSequence;
        _brushCache[cacheKey] = nb;
        return nb;
    }

    private static Color? SampleAverageColor(ImageSource? source)
    {
        // Through the snapshot so the buffer cannot be replaced by a decode worker between the
        // length check and the sampling loop. No decode is requested: this is the stroke-fallback
        // colour for a brush whose source has already been resolved elsewhere.
        if (source is BitmapImage bitmap &&
            bitmap.TryGetPixelSnapshot(out var snapshot) &&
            snapshot is { Pixels.Length: >= 4 })
        {
            var pixels = snapshot.Pixels;

            // Pixels are BGRA8 stored as Pbgra32. Sample on a coarse grid to
            // keep this O(1) — full-image averaging on a 4K texture is wasted
            // work for a fallback color.
            const int MaxSamples = 64;
            int totalPixels = pixels.Length / 4;
            int step = Math.Max(1, totalPixels / MaxSamples);

            long sumB = 0, sumG = 0, sumR = 0, sumA = 0;
            int count = 0;
            for (int i = 0; i < totalPixels; i += step)
            {
                int off = i * 4;
                sumB += pixels[off];
                sumG += pixels[off + 1];
                sumR += pixels[off + 2];
                sumA += pixels[off + 3];
                count++;
            }

            if (count == 0) return null;
            return Color.FromArgb(
                (byte)(sumA / count),
                (byte)(sumR / count),
                (byte)(sumG / count),
                (byte)(sumB / count));
        }

        return null;
    }

    // ────────────────────────────────────────────────────────────────────────
    //  ImageBrush fill: clip the shape, tile the bitmap.
    //
    //  The native brush API only knows solid + gradient brushes, so an
    //  ImageBrush fill cannot be passed through GetNativeBrush — we reach
    //  for the bitmap pipeline instead. The shape's geometry becomes a
    //  clip layer; TileBrushHelper lays out the bitmap tiles inside that
    //  clip according to the brush's Viewport / Viewbox / Stretch / Tile
    //  / Alignment properties; each tile is one DrawBitmap call (with an
    //  optional flip transform around the tile center for FlipX / FlipY /
    //  FlipXY tile modes).
    //
    //  Each TryFill*AsImageBrush helper returns true if it claims the brush —
    //  i.e. the call site must NOT fall through to GetNativeBrush. The
    //  return value does NOT signal that pixels were actually emitted: a
    //  null ImageSource or a degenerate viewport is still a successful
    //  "claim" because the alternative (a black SolidColorBrush stand-in)
    //  is worse than nothing.

    /// <summary>
    /// Encodes which native clip primitive bounds an ImageBrush fill. Avoids
    /// allocating a per-call closure on the rendering hot path by passing the
    /// shape parameters by-value.
    /// </summary>
    private enum ImageBrushClipKind
    {
        None,
        /// <summary>Axis-aligned rectangular clip via <c>PushClip</c>.</summary>
        Rect,
        /// <summary>Rounded-rectangle clip via <c>PushRoundedRectClip</c>.</summary>
        RoundedRect,
        /// <summary>Ellipse clip — degenerate rounded-rect with rx = w/2, ry = h/2.</summary>
        Ellipse,
        PerCorner
    }

    private bool TryFillRectangleAsImageBrush(Brush? brush, float x, float y, float w, float h)
    {
        if (brush is not ImageBrush imageBrush) return false;
        FillImageBrushTiles(imageBrush, new Rect(x, y, w, h),
            ImageBrushClipKind.Rect, x, y, w, h, 0, 0);
        return true;
    }

    private bool TryFillRoundedRectangleAsImageBrush(Brush? brush,
        float x, float y, float w, float h, float rx, float ry)
    {
        if (brush is not ImageBrush imageBrush) return false;
        var kind = (rx > 0 || ry > 0) ? ImageBrushClipKind.RoundedRect : ImageBrushClipKind.Rect;
        var radius = new Size(rx, ry);
        FillImageBrushTiles(imageBrush, new Rect(x, y, w, h),
            kind, x, y, w, h, rx, ry,
            new NativeEllipticalClip(new Rect(x, y, w, h), new(radius, radius, radius, radius), ClipEdges.All));
        return true;
    }

    private bool TryFillPerCornerRoundedAsImageBrush(Brush? brush,
        float x, float y, float w, float h,
        float tl, float tr, float br, float bl)
    {
        if (brush is not ImageBrush imageBrush) return false;
        var radii = new Jalium.UI.Styling.CssUsedBorderRadii(new(tl, tl), new(tr, tr), new(br, br), new(bl, bl));
        FillImageBrushTiles(imageBrush, new Rect(x, y, w, h),
            ImageBrushClipKind.PerCorner, x, y, w, h, 0, 0,
            new NativeEllipticalClip(new Rect(x, y, w, h), radii, ClipEdges.All));
        return true;
    }

    private bool TryFillEllipseAsImageBrush(Brush? brush,
        float cx, float cy, float radiusX, float radiusY)
    {
        if (brush is not ImageBrush imageBrush) return false;
        var x = cx - radiusX;
        var y = cy - radiusY;
        var w = radiusX * 2;
        var h = radiusY * 2;
        // PushRoundedRectClip with rx=radiusX, ry=radiusY on a (2r × 2r) box
        // is exactly an ellipse — the native rounded-rect clip degenerates
        // to a pure ellipse path when corner radius equals half-extent.
        FillImageBrushTiles(imageBrush, new Rect(x, y, w, h),
            ImageBrushClipKind.Ellipse, x, y, w, h, radiusX, radiusY,
            new NativeEllipticalClip(new Rect(x, y, w, h),
                new(new(radiusX, radiusY), new(radiusX, radiusY), new(radiusX, radiusY), new(radiusX, radiusY)), ClipEdges.All));
        return true;
    }

    /// <summary>
    /// Common ImageBrush fill driver: resolves the source bitmap, computes the
    /// tile placements, pushes the shape clip described by
    /// (<paramref name="clipKind"/>, <paramref name="clipX"/>, <paramref name="clipY"/>,
    /// <paramref name="clipW"/>, <paramref name="clipH"/>, <paramref name="clipRx"/>,
    /// <paramref name="clipRy"/>), and emits one DrawBitmap call per tile (with a flip
    /// transform when the tile mode requires it). Bails out cleanly if the source is
    /// missing or the layout produces no tiles — the shape clip is pushed only after
    /// we know there is something to draw, so callers always get matched push/pop pairs.
    /// </summary>
    private void FillImageBrushTiles(ImageBrush imageBrush, Rect shapeBounds,
        ImageBrushClipKind clipKind,
        float clipX, float clipY, float clipW, float clipH,
        float clipRx, float clipRy, NativeEllipticalClip? contour = null)
    {
        if (imageBrush.CssImageLayout is { } layout &&
            shapeBounds.Width > 0 && shapeBounds.Height > 0)
        {
            if (layout.Resolve(shapeBounds.Width, shapeBounds.Height) is not ImageBrush resolved) return;
            imageBrush = resolved;
        }
        if (imageBrush.ImageSource is null) return;
        var brushTransform = TileBrushHelper.ComputeBrushTransform(imageBrush, shapeBounds, Offset);
        if (!brushTransform.TryInvert(out var inverseBrush)) return;

        // shapeBounds is already in this context's drawing space (callers add Offset before
        // handing it over). A CSS-sized tile can be larger than that paint area, so request
        // enough source pixels for the full tile before converting to device pixels.
        // Cover mode also asks the bucket resolver for the larger axis ratio.
        var imageSource = imageBrush.ImageSource;
        var svgViewportSize = ImageBrushSampler.VectorViewportSize(imageBrush, shapeBounds);
        var requestWidth = shapeBounds.Width;
        var requestHeight = shapeBounds.Height;
        if (svgViewportSize is { } imageSize)
        {
            requestWidth = Math.Max(requestWidth, imageSize.Width);
            requestHeight = Math.Max(requestHeight, imageSize.Height);
        }
        else if (imageBrush.CssBackgroundLayout is { } cssLayout && imageSource.Width > 0 && imageSource.Height > 0)
        {
            var image = cssLayout.ImageRect(shapeBounds, imageSource);
            if (!image.IsEmpty)
            {
                requestWidth = Math.Max(requestWidth, image.Width);
                requestHeight = Math.Max(requestHeight, image.Height);
            }
        }
        GetTransformScale(out var sx, out var sy);
        var (hintW, hintH) = ToDeviceHint(
            (int)Math.Clamp(Math.Ceiling(requestWidth * sx), 0d, 16384d),
            (int)Math.Clamp(Math.Ceiling(requestHeight * sy), 0d, 16384d));

        var nativeBitmap = TryResolveVectorImageSource(imageSource, out var vectorDrawing, out var vectorViewport, svgViewportSize)
            ? GetOrCreateVectorNativeBitmap(imageSource, vectorDrawing!, vectorViewport, hintW, hintH,
                svgViewportSize)
            : GetNativeBitmap(
                imageSource,
                hintW,
                hintH,
                hintCover: imageBrush.Stretch == Stretch.UniformToFill);
        if (nativeBitmap is null) return;

        var imgW = imageSource.Width > 0 ? imageSource.Width : nativeBitmap.Width;
        var imgH = imageSource.Height > 0 ? imageSource.Height : nativeBitmap.Height;
        if (imgW <= 0 || imgH <= 0) return;

        var placements = TileBrushHelper.ComputeTilePlacements(imageBrush, shapeBounds, imgW, imgH,
            TileBrushHelper.TransformBounds(shapeBounds, inverseBrush));
        if (placements.Count == 0) return;

        var opacity = (float)Math.Clamp(imageBrush.Opacity, 0.0, 1.0);
        if (opacity <= 0) return;

        var scalingMode = imageBrush.ScalingMode;

        // For the common default case (Viewport == shape, TileMode.None,
        // Stretch.Fill, no Viewbox crop) the single placement's ClipRect
        // equals shapeBounds — the per-tile clip would be redundant. Detect
        // and skip it to halve native PushClip / PopClip pressure on the
        // hot path (Border.Background = ImageBrush is by far the most
        // common scenario).
        bool perTileClipNeeded = !brushTransform.IsIdentity || placements.Count > 1 ||
            !RectsApproximatelyEqual(placements[0].ClipRect, shapeBounds);

        var hasShapeClip = clipKind != ImageBrushClipKind.None;
        var usedContour = contour is { } nativeContour && _renderTarget.TryPushEllipticalRectClip(nativeContour);
        if (hasShapeClip && !usedContour)
        {
            if (contour is { } fallbackContour)
                PushImageBrushContourFallback(fallbackContour, clipX, clipY, clipW, clipH);
            else
                PushImageBrushShapeClip(clipKind, clipX, clipY, clipW, clipH, clipRx, clipRy);
        }
        var transformed = !brushTransform.IsIdentity;
        if (transformed)
            _renderTarget.PushTransform([(float)brushTransform.M11, (float)brushTransform.M12,
                (float)brushTransform.M21, (float)brushTransform.M22, (float)brushTransform.OffsetX, (float)brushTransform.OffsetY]);
        try
        {
            for (int i = 0; i < placements.Count; i++)
            {
                DrawImageBrushTile(nativeBitmap, placements[i], opacity, scalingMode, perTileClipNeeded);
            }
        }
        finally
        {
            if (transformed) _renderTarget.PopTransform();
            if (hasShapeClip) _renderTarget.PopClip();
        }
    }

    private void PushImageBrushContourFallback(in NativeEllipticalClip contour,
        float x, float y, float w, float h)
    {
        static bool Same(float a, float b) => Math.Abs(a - b) <= 0.0001f;
        var uniformX = Same(contour.TopLeftX, contour.TopRightX) &&
                       Same(contour.TopLeftX, contour.BottomRightX) &&
                       Same(contour.TopLeftX, contour.BottomLeftX);
        var uniformY = Same(contour.TopLeftY, contour.TopRightY) &&
                       Same(contour.TopLeftY, contour.BottomRightY) &&
                       Same(contour.TopLeftY, contour.BottomLeftY);
        if (uniformX && uniformY)
        {
            // The legacy rounded-rect ABI already carries independent X/Y radii. Preserve common
            // ellipses and uniformly rounded image backgrounds even when an older native payload
            // does not expose the optional per-corner elliptical side interface.
            _renderTarget.PushRoundedRectClip(x, y, w, h, contour.TopLeftX, contour.TopLeftY);
            return;
        }

        var circular = Same(contour.TopLeftX, contour.TopLeftY) &&
                       Same(contour.TopRightX, contour.TopRightY) &&
                       Same(contour.BottomRightX, contour.BottomRightY) &&
                       Same(contour.BottomLeftX, contour.BottomLeftY);
        if (circular)
        {
            _renderTarget.PushPerCornerRoundedRectClip(x, y, w, h,
                contour.TopLeftX, contour.TopRightX, contour.BottomRightX, contour.BottomLeftX);
            return;
        }

        Jalium.UI.Styling.CssDiagnostics.Report("border-radius",
            Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
            typeof(RenderTargetDrawingContext),
            "this native backend does not implement two-axis image-brush corner clipping");
        // Keep all four horizontal radii on the legacy circular ABI. It cannot preserve the Y
        // axis, but it still preserves square corners and corner independence instead of
        // discarding the whole contour to a rectangular clip.
        _renderTarget.PushPerCornerRoundedRectClip(x, y, w, h,
            contour.TopLeftX, contour.TopRightX, contour.BottomRightX, contour.BottomLeftX);
    }

    private void PushImageBrushShapeClip(ImageBrushClipKind kind,
        float x, float y, float w, float h, float rx, float ry)
    {
        switch (kind)
        {
            case ImageBrushClipKind.RoundedRect:
            case ImageBrushClipKind.Ellipse:
                _renderTarget.PushRoundedRectClip(x, y, w, h, rx, ry);
                break;
            case ImageBrushClipKind.Rect:
            default:
                _renderTarget.PushClip(x, y, w, h);
                break;
        }
    }

    // Reusable matrix buffer for per-tile flip transforms — keeps the inner
    // tile loop allocation-free. Row layout matches PushTransform's contract:
    // [m11, m12, m21, m22, dx, dy].
    private readonly float[] _imageBrushFlipMatrix = new float[6];

    private void DrawImageBrushTile(NativeBitmap bitmap, TileBrushHelper.TilePlacement placement,
        float opacity, BitmapScalingMode scalingMode, bool pushTileClip)
    {
        var clip = placement.ClipRect;
        var dst = placement.ImageDestRect;

        // Tile out of the screen entirely — skip the native call.
        if (clip.Width <= 0 || clip.Height <= 0) return;
        if (dst.Width <= 0 || dst.Height <= 0) return;

        if (pushTileClip)
        {
            _renderTarget.PushClip((float)clip.X, (float)clip.Y, (float)clip.Width, (float)clip.Height);
        }

        bool needsFlip = placement.FlipX || placement.FlipY;
        if (needsFlip)
        {
            // Flip about the tile's center so the bitmap stays inside its
            // clip rectangle. The native compose rule is `new = old * incoming`,
            // so this matrix is applied to the bitmap-local coords first and
            // composes correctly with any caller-pushed transform on top.
            var cx = (float)(clip.X + clip.Width * 0.5);
            var cy = (float)(clip.Y + clip.Height * 0.5);
            var sx = placement.FlipX ? -1f : 1f;
            var sy = placement.FlipY ? -1f : 1f;
            var dx = placement.FlipX ? 2f * cx : 0f;
            var dy = placement.FlipY ? 2f * cy : 0f;
            var m = _imageBrushFlipMatrix;
            m[0] = sx; m[1] = 0f;
            m[2] = 0f; m[3] = sy;
            m[4] = dx; m[5] = dy;
            _renderTarget.PushTransform(m);
        }

        try
        {
            _renderTarget.DrawBitmap(bitmap,
                (float)dst.X, (float)dst.Y,
                (float)dst.Width, (float)dst.Height,
                opacity,
                scalingMode);
        }
        finally
        {
            if (needsFlip) _renderTarget.PopTransform();
            if (pushTileClip) _renderTarget.PopClip();
        }
    }

    private static bool RectsApproximatelyEqual(Rect a, Rect b)
    {
        const double Eps = 0.5; // half-pixel tolerance — clip rects are pixel-snapped on the native side
        return Math.Abs(a.X - b.X) < Eps &&
               Math.Abs(a.Y - b.Y) < Eps &&
               Math.Abs(a.Width - b.Width) < Eps &&
               Math.Abs(a.Height - b.Height) < Eps;
    }

    internal static float EffectiveBrushAlpha(byte alpha, double opacity)
    {
        return alpha / 255f * (float)Math.Clamp(opacity, 0.0, 1.0);
    }

    internal static float[] MarshalGradientStops(
        IList<GradientStop> stops,
        double opacity, ColorInterpolationMode mode = ColorInterpolationMode.SRgbLinearInterpolation)
    {
        var arr = new float[stops.Count * 5];
        for (int i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            int off = i * 5;
            arr[off] = (float)s.Offset;
            // The ABI carries encoded sRGB; preserve extended scRGB inputs
            // until native interpolation, instead of first clipping to bytes.
            var color = s.Color;
            var linear = mode == ColorInterpolationMode.ScRgbLinearInterpolation;
            arr[off + 1] = linear ? (float)GradientColorRamp.EncodeLinear(color.ScR) : color.R / 255f;
            arr[off + 2] = linear ? (float)GradientColorRamp.EncodeLinear(color.ScG) : color.G / 255f;
            arr[off + 3] = linear ? (float)GradientColorRamp.EncodeLinear(color.ScB) : color.B / 255f;
            arr[off + 4] = color.ScA * (float)Math.Clamp(opacity, 0, 1);
        }
        return arr;
    }

    private long ComputeGradientPaintBoundsKey(float bx, float by, float bw, float bh) =>
        unchecked((ComputeGradientBoundsKey(bx, by, bw, bh) ^
            ComputeGradientBoundsKey((float)Offset.X, (float)Offset.Y, 0, 0)) * 0x100000001b3L);

    private static long ComputeGradientBoundsKey(
        float bx,
        float by,
        float bw,
        float bh)
    {
        const long FnvOffsetBasis =
            unchecked((long)0xcbf29ce484222325UL);
        const long FnvPrime =
            unchecked((long)0x100000001b3UL);

        long hash = FnvOffsetBasis;
        hash = unchecked(
            (hash ^ BitConverter.SingleToInt32Bits(bx)) * FnvPrime);
        hash = unchecked(
            (hash ^ BitConverter.SingleToInt32Bits(by)) * FnvPrime);
        hash = unchecked(
            (hash ^ BitConverter.SingleToInt32Bits(bw)) * FnvPrime);
        hash = unchecked(
            (hash ^ BitConverter.SingleToInt32Bits(bh)) * FnvPrime);
        return hash == 0 ? 1 : hash;
    }

    /// <summary>
    /// Maps the WPF-ordered <see cref="GradientSpreadMethod"/> (Pad=0, Reflect=1,
    /// Repeat=2) to the native ABI extend convention (0=Pad, 1=Repeat, 2=Reflect).
    /// </summary>
    private static uint ToNativeExtendMode(GradientSpreadMethod spread) => spread switch
    {
        GradientSpreadMethod.Repeat => 1u,
        GradientSpreadMethod.Reflect => 2u,
        _ => 0u,
    };

    private NativeBrush? CreateNativeLinearGradient(LinearGradientBrush brush,
        float bx, float by, float bw, float bh)
    {
        if (brush.GradientStops.Count == 0)
            return null;

        var bounds = new Rect(bx, by, bw, bh);
        var transform = GradientPaintCoordinates.GradientToTarget(brush, bounds, Offset);
        if (!GradientPaintCoordinates.TryInvert(transform, out _)) return null;
        var start = GradientPaintCoordinates.MapPoint(brush, brush.StartPoint, bounds, Offset);
        var end = GradientPaintCoordinates.MapPoint(brush, brush.EndPoint, bounds, Offset);
        float sx = (float)start.X, sy = (float)start.Y, ex = (float)end.X, ey = (float)end.Y;

        // Guard against degenerate gradient line (start == end).
        if (sx == ex && sy == ey)
            return null;

        var stops = MarshalGradientStops(
            brush.GradientStops,
            brush.Opacity, brush.ColorInterpolationMode);
        var nb = _context.CreateLinearGradientBrush(sx, sy, ex, ey, stops, (uint)brush.GradientStops.Count, ToNativeExtendMode(brush.SpreadMethod));
        if (!nb.IsValid)
        {
            nb.Dispose();
            return null;
        }

        nb.LastAccessSequence = ++_brushCacheSequence;
        nb.SetColorInterpolationMode(brush.ColorInterpolationMode);
        if (!nb.SetPaintTransform(transform)) return null;
        nb.CachedGradientContentHash = brush.ComputeContentHash();
        nb.CachedBoundsKey =
            ComputeGradientPaintBoundsKey(bx, by, bw, bh);
        var cacheKey = new BrushCacheKey(brush, nb.CachedBoundsKey);

        // Replace previous cached entry if any
        if (_brushCache.TryGetValue(cacheKey, out var old))
            old.Dispose();
        _brushCache[cacheKey] = nb;
        return nb;
    }

    private NativeBrush? CreateNativeRadialGradient(RadialGradientBrush brush,
        float bx, float by, float bw, float bh)
    {
        if (brush.GradientStops.Count == 0)
            return null;

        var bounds = new Rect(bx, by, bw, bh);
        var transform = GradientPaintCoordinates.GradientToTarget(brush, bounds, Offset);
        if (!GradientPaintCoordinates.TryInvert(transform, out _)) return null;
        var center = GradientPaintCoordinates.MapPoint(brush, brush.Center, bounds, Offset);
        var origin = GradientPaintCoordinates.MapPoint(brush, brush.GradientOrigin, bounds, Offset);
        float cx = (float)center.X, cy = (float)center.Y, ox = (float)origin.X, oy = (float)origin.Y;
        float rx = (float)GradientPaintCoordinates.MapRadius(brush, brush.RadiusX, bw);
        float ry = (float)GradientPaintCoordinates.MapRadius(brush, brush.RadiusY, bh);
        var focalRadius = GradientPaintCoordinates.MapRadius(brush, brush.SvgFocalRadius, bw);
        var radialGeometry = new RadialGradientGeometry(center, origin,
            GradientPaintCoordinates.MapRadius(brush, brush.RadiusX, bw),
            GradientPaintCoordinates.MapRadius(brush, brush.RadiusY, bh), focalRadius, brush.UsesSvgRadialInterpolation);

        var stops = MarshalGradientStops(
            brush.GradientStops,
            brush.Opacity, brush.ColorInterpolationMode);
        var nb = _context.CreateRadialGradientBrush(cx, cy, rx, ry, ox, oy, stops, (uint)brush.GradientStops.Count, ToNativeExtendMode(brush.SpreadMethod));
        if (!nb.IsValid)
        {
            nb.Dispose();
            return null;
        }

        if (brush.UsesSvgRadialInterpolation) nb.SetRadialGeometry(focalRadius, radialGeometry.Flags);

        nb.LastAccessSequence = ++_brushCacheSequence;
        nb.SetColorInterpolationMode(brush.ColorInterpolationMode);
        if (!nb.SetPaintTransform(transform)) return null;
        nb.CachedGradientContentHash = brush.ComputeContentHash();
        nb.CachedBoundsKey =
            ComputeGradientPaintBoundsKey(bx, by, bw, bh);
        var cacheKey = new BrushCacheKey(brush, nb.CachedBoundsKey);

        // Replace previous cached entry if any
        if (_brushCache.TryGetValue(cacheKey, out var old))
            old.Dispose();
        _brushCache[cacheKey] = nb;
        return nb;
    }

    private NativeTextFormat? GetTextFormat(
        string fontFamily,
        double fontSize,
        int fontWeight,
        int fontStyle,
        int textRenderingMode,
        int textFormattingMode,
        int textHintingMode,
        bool subpixelPositioning = false, bool noWrap = false, TextAlignment textAlignment = TextAlignment.Left, FlowDirection flowDirection = FlowDirection.LeftToRight, bool naturalDirection = false)
    {
        if (string.IsNullOrWhiteSpace(fontFamily))
        {
            fontFamily = FrameworkElement.DefaultFontFamilyName;
        }

        if (double.IsNaN(fontSize) || double.IsInfinity(fontSize) || fontSize <= 0)
        {
            fontSize = 12;
        }

        // TextOptions modes are part of the cache key — the native format
        // stores them, and two elements asking for the same family/size/weight
        // /style but different rendering/hinting modes (e.g. an authoring
        // canvas next to a Grayscale text panel inside a ClearType chrome)
        // must NOT share one cached handle: the second caller would otherwise
        // silently get the first caller's mode.
        var key = new TextFormatCacheKey(
            fontFamily,
            fontSize,
            fontWeight,
            fontStyle,
            textRenderingMode,
            textFormattingMode,
            textHintingMode,
            subpixelPositioning, noWrap, textAlignment, naturalDirection ? 2 : (int)flowDirection, TextMeasurement.FontCacheEpoch);

        if (_textFormatCache.TryGetValue(key, out var cached) && cached.IsValid)
        {
            cached.LastAccessSequence = ++_textFormatCacheSequence;
            return cached;
        }

        // Resolve the family STACK the same way measurement does. Both paths must land on the
        // same typeface or the layout is computed for one font and the glyphs drawn in another:
        // DirectWrite does not reject an unknown family here, it quietly substitutes a default,
        // so the mismatch is silent and shows up only as text overflowing its own measured box
        // (a trailing glyph clipped by any container sized to that box).
        var format = TextMeasurement.CreateTextFormatFromFamilyList(
            _context, fontFamily, (float)fontSize, fontWeight, fontStyle);
        if (format != null)
        {
            // Push the resolved TextOptions modes into the freshly created
            // native format. These are per-format on the native side, stored
            // on the TextFormat base class; the backend reads them on every
            // DrawText (D3D12 glyph atlas keys off them; Vulkan maps to
            // LOGFONT.lfQuality). Calling the setter on Auto / Ideal / Auto
            // is harmless because the native side just stores the value.
            if (noWrap) format.SetNoWrap(true);
            format.SetTextAlignment(textAlignment);
            format.TrySetTextDirection(naturalDirection ? 2 : (int)flowDirection);
            format.SetTextRenderingMode(textRenderingMode);
            format.SetTextFormattingMode(textFormattingMode);
            format.SetTextHintingMode(textHintingMode);
            // Sub-pixel positioning is a placement policy derived by DrawText from
            // TextFormattingMode (Ideal → on, Display → off) plus the live-scale
            // branch, which always asks for it. It is part of the cache key above,
            // so a Display-mode label and an Ideal-mode label with the same font
            // never share a native format.
            if (subpixelPositioning)
            {
                format.SetSubpixelPositioning(true);
            }
            format.LastAccessSequence = ++_textFormatCacheSequence;
            _textFormatCache[key] = format;
        }

        return format;
    }

    /// <summary>
    /// Effective per-axis scale of the transform currently pushed on this context.
    /// </summary>
    /// <remarks>
    /// <c>_currentNativeMatrix</c> is [m11, m12, m21, m22, dx, dy] and mirrors exactly the
    /// in-tree PushTransform stack — RenderTransform, LayoutTransform, ScrollViewer zoom. It does
    /// NOT include the render target's DPI scale, which the native side applies on its own; see
    /// <see cref="ToDeviceHint"/> for the conversion that does.
    /// </remarks>
    private void GetTransformScale(out double scaleX, out double scaleY)
    {
        scaleX = Math.Sqrt(_currentNativeMatrix[0] * _currentNativeMatrix[0]
                         + _currentNativeMatrix[1] * _currentNativeMatrix[1]);
        scaleY = Math.Sqrt(_currentNativeMatrix[2] * _currentNativeMatrix[2]
                         + _currentNativeMatrix[3] * _currentNativeMatrix[3]);
        if (!(scaleX > 0) || !double.IsFinite(scaleX)) scaleX = 1;
        if (!(scaleY > 0) || !double.IsFinite(scaleY)) scaleY = 1;
    }

    /// <summary>
    /// Converts a transform-space size into the device-pixel decode hint <see cref="GetNativeBitmap"/>
    /// takes, by folding in this render target's DPI scale.
    /// </summary>
    /// <remarks>
    /// This is the whole reason the hint does not come from <c>FrameworkElement.LayoutDpiScale</c>:
    /// that is a process-global static assigned by whichever window last handled a DPI change, so
    /// on a mixed-DPI multi-monitor desktop every window but one asks for the wrong number of
    /// pixels. The render target owns the DPI of the monitor it is actually presenting to.
    /// </remarks>
    private (int Width, int Height) ToDeviceHint(int transformSpaceWidth, int transformSpaceHeight)
    {
        if (transformSpaceWidth <= 0 || transformSpaceHeight <= 0)
        {
            return (0, 0);
        }

        var dpiX = _renderTarget.DpiScaleX;
        var dpiY = _renderTarget.DpiScaleY;
        if (!(dpiX > 0) || !double.IsFinite(dpiX)) dpiX = 1;
        if (!(dpiY > 0) || !double.IsFinite(dpiY)) dpiY = 1;

        // Clamped to the same ceiling RequestDecode clamps to, so an absurd transform cannot ask
        // the decoder for a buffer nothing could allocate.
        return (
            (int)Math.Clamp(Math.Ceiling(transformSpaceWidth * dpiX), 1d, 16384d),
            (int)Math.Clamp(Math.Ceiling(transformSpaceHeight * dpiY), 1d, 16384d));
    }

    /// <summary>
    /// Stable identity for an image source in diagnostics records, without forcing every source
    /// type to grow a diagnostics API.
    /// </summary>
    private static string DescribeImageSource(ImageSource imageSource) =>
        imageSource switch
        {
            BitmapImage bitmap => bitmap.DiagnosticSourceName,
            _ => imageSource.GetType().Name,
        };

    /// <summary>
    /// Resolves the GPU texture for an image source — and, for a deferred source that has not
    /// decoded yet, REQUESTS that decode on the way through.
    /// </summary>
    /// <param name="imageSource">The source to realize.</param>
    /// <param name="hintPixelWidth">
    /// Device-pixel width the caller is about to draw into, or 0 when unknown. Advisory: it feeds
    /// the display-bucket ladder, which only ever grows, so an under-estimate costs sharpness on
    /// one frame and an over-estimate costs resident bytes.
    /// </param>
    /// <param name="hintPixelHeight">Device-pixel height, same contract as
    /// <paramref name="hintPixelWidth"/>.</param>
    /// <param name="hintCover">
    /// True when the caller will scale the image to COVER its rect (<c>Stretch.UniformToFill</c>),
    /// so the bucket must satisfy the larger axis ratio rather than the smaller one.
    /// </param>
    /// <remarks>
    /// <para>This method is the single choke point every bitmap consumer funnels through —
    /// <c>DrawImage</c>, the <c>ImageBrush</c> tile filler, the vector raster cache, animated
    /// frames — which is exactly why the decode request belongs here and nowhere else. It used to
    /// live in <c>Image.OnRender</c>, so an <c>ImageBrush</c>, an <c>ImageDrawing</c> or a
    /// <c>Shape.Fill</c> backed by a URI bitmap had NOTHING in the process that would ever ask for
    /// its pixels: this method saw a pending deferred source, returned null, and did so again on
    /// every subsequent frame forever. Permanently blank, with no error anywhere.</para>
    /// <para>The size hints come from the caller's true device rect (its draw rect folded through
    /// the live transform stack and the render target's own DPI), never from a process-global DPI
    /// scale. A process-global is wrong under a RenderTransform, wrong under ScrollViewer zoom,
    /// and wrong for every window that is not on the primary monitor.</para>
    /// </remarks>
    private NativeBitmap? GetNativeBitmap(
        ImageSource imageSource,
        int hintPixelWidth = 0,
        int hintPixelHeight = 0,
        bool hintCover = false)
    {
        if (imageSource == null) return null;

        // The choke point every bitmap consumer funnels through, which is why the "still in use"
        // stamp belongs here as well as in DrawImage: an ImageBrush tile fill, an ImageDrawing or a
        // Shape.Fill backed by the same source reaches this method and nothing else, so stamping
        // only at DrawImage would leave a brush-painted image unprotected from an idle element that
        // shares its source.
        imageSource.MarkDrawn();

        // Animated bitmaps are just a sequence of BitmapImage frames + a timer.
        // Forward to whichever BitmapImage frame is currently displayed so each
        // frame gets its own cache entry (and gets evicted naturally as the
        // animation rotates through frames). The frame timer drives
        // FrameChanged → InvalidateVisual on the host control, which re-enters
        // this path with the new CurrentFrame on the next render pass.
        if (imageSource is Jalium.UI.Media.AnimatedBitmap animated)
        {
            var current = animated.CurrentFrame;
            return current != null
                ? GetNativeBitmap(current, hintPixelWidth, hintPixelHeight, hintCover)
                : null;
        }

        // A deferred BitmapImage whose encoded bytes turned out to hold several frames carries an
        // internal AnimatedBitmap substitute, discovered by the metadata probe. Forwarding to it
        // here — through the same path a top-level AnimatedBitmap takes — is what makes
        // <Image Source="cat.gif"/> animate for EVERY consumer, without the framework ever writing
        // to the application's Source property. ImageSourceLoader could only make that swap when
        // the encoded bytes were already materialised, which a deferred source's never are, so the
        // XAML type converter's own path always produced a static first frame.
        //
        // No recursion risk: the substitute's frames are eager BitmapImages built from decoded
        // pixels, so they carry no substitute of their own.
        if (imageSource is BitmapImage { AnimatedSubstitute: { } animatedSubstitute })
        {
            return GetNativeBitmap(animatedSubstitute, hintPixelWidth, hintPixelHeight, hintCover);
        }

        // A cached upload must not prevent a resized ImageBrush from asking
        // the deferred decoder for a larger display bucket.
        if (imageSource is BitmapImage requestedImage && (hintPixelWidth > 0 || hintPixelHeight > 0))
            requestedImage.RequestDecode(hintPixelWidth, hintPixelHeight, hintCover);

        // Reference identity is not enough for ANY source whose pixels can be replaced in place:
        // a rewritten WriteableBitmap and a BitmapImage that upgraded its display bucket both keep
        // the same instance. ContentGeneration is the one stamp that covers both (and reads 0 for
        // genuinely immutable sources, which compares equal forever exactly as before).
        var currentGeneration = imageSource.ContentGeneration;

        if (_bitmapCache.TryGetValue(imageSource, out var cached))
        {
            bool stale = cached.ContentGeneration != currentGeneration;

            if (!stale && cached.Bitmap.IsValid)
            {
                cached.LastAccessSequence = ++_bitmapCacheSequence;
                cached.LastFrameUsed = _currentFrameId;
                return cached.Bitmap;
            }

            // Hot path: WriteableBitmap content changed but the native bitmap is still
            // valid AND has the same dimensions → update pixels in place. D3D12 reuses
            // the default-heap texture (skipping CreateCommittedResource per frame),
            // Vulkan just rewrites the staging pixel buffer. This is what keeps the
            // swap chain stable when video streams 1080p frames at 30+fps.
            if (cached.Bitmap.IsValid &&
                imageSource is WriteableBitmap writeableUpdate &&
                cached.Bitmap.Width == (uint)writeableUpdate.PixelWidth &&
                cached.Bitmap.Height == (uint)writeableUpdate.PixelHeight &&
                cached.Bitmap.TryUpdatePixels(
                    writeableUpdate.BackBufferArray,
                    writeableUpdate.PixelWidth,
                    writeableUpdate.PixelHeight,
                    writeableUpdate.BackBufferStride))
            {
                cached.ContentGeneration = currentGeneration;
                cached.LastAccessSequence = ++_bitmapCacheSequence;
                cached.LastFrameUsed = _currentFrameId;
                return cached.Bitmap;
            }

            RemoveBitmapCacheEntry(imageSource, cached);
        }

        NativeBitmap? nativeBitmap = null;

        // Stamp the entry with the generation of the pixels ACTUALLY uploaded, not with the value
        // read at method entry. A publish that lands between the two makes the two differ, and
        // stamping the newer one would mark the older texture current — a permanently stale
        // upload. Stamping the older one costs one extra frame, and the compare above corrects it.
        var uploadedGeneration = currentGeneration;

        if (imageSource is BitmapImage bitmapImage)
        {
            BitmapPixelSnapshot? snapshot = null;
            try
            {
                // THE decode driver. Every bitmap consumer in the framework reaches this line, so
                // this is where "somebody wants these pixels, at about this size" is recorded —
                // not in Image.OnRender, which only exists for one of those consumers.
                //
                // Idempotent and cheap: a non-deferred source returns immediately, and a deferred
                // one only enqueues work when the request can reach a strictly larger display
                // bucket than the one already published. Calling it once per draw is therefore a
                // lock acquisition, not a decode.
                //
                // Gated on a known axis, and that gate is load-bearing. An all-zero request is not
                // "no request" to the deferred decoder — it means "the caller does not know the
                // size, so it may need every pixel", and it resolves to the source's NATURAL size.
                // Since a display bucket may only ever grow, forwarding a degenerate frame's (0,0)
                // once would pin the full-resolution raster resident for the life of the source. A
                // renderer always knows its own rect, so (0,0) here is never an honest request for
                // full resolution; the only caller entitled to make that request is layout, which
                // does so explicitly through Image.RequestBitmapDecode.
                if (hintPixelWidth > 0 || hintPixelHeight > 0)
                {
                    bitmapImage.RequestDecode(hintPixelWidth, hintPixelHeight, hintCover);
                }

                if (!bitmapImage.TryGetPixelSnapshot(out snapshot) || snapshot is null)
                {
                    // No pixels yet. For a deferred source that is simply "the decode is still in
                    // flight" and the request above is what finishes it. For a NON-deferred source
                    // whose buffer the idle reclaimer dropped, this rebuilds it from the encoded
                    // bytes rather than letting every GPU cache miss pay a full native decode.
                    // Both states look identical from here, which is why the restore must be tried
                    // for both rather than being gated behind a pending check — gating it is what
                    // made a reclaimed deferred source unreachable to the restore path entirely.
                    bitmapImage.TryRestorePixelData();
                    bitmapImage.TryGetPixelSnapshot(out snapshot);
                }

                if (snapshot is not null)
                {
                    // One consistent tuple: buffer, dimensions, stride and channel order were
                    // produced together and published with a single reference write. Reading them
                    // as four independent properties is what let the render thread pair a 64x64
                    // buffer with 512x512 dimensions mid-publish and hand an out-of-range upload
                    // to the backend — a black rectangle, or worse.
                    uploadedGeneration = snapshot.Generation;
                    nativeBitmap = UploadSnapshot(snapshot);
                }
                else if (!bitmapImage.IsDeferredDecodePending &&
                         bitmapImage.ImageData is { Length: > 0 } encodedBytes)
                {
                    // Encoded-bytes fallback for a source that has no pixel buffer and no deferred
                    // decoder behind it. Deliberately NOT taken for a pending deferred source:
                    // that would run a full synchronous native decode on the render thread, which
                    // is precisely what the deferred scheduler exists to avoid.
                    nativeBitmap = _context.CreateBitmap(encodedBytes);
                }
            }
            catch (Exception ex)
            {
                // NOT Debug.WriteLine. That is [Conditional("DEBUG")] and therefore absent from
                // the builds users run, which is the entire reason a GPU upload failure — VRAM
                // exhaustion, a dimension over the adapter's D3D12_REQ_TEXTURE2D limit on a
                // FL9_3/FL10_x WARP or RDP adapter, a device-removed frame — presented as a black
                // rectangle with no evidence anywhere. ImageDiagnostics is live in Release.
                ImageDiagnostics.UploadFailed(
                    DescribeImageSource(imageSource),
                    "BitmapImage upload",
                    snapshot?.Width ?? bitmapImage.PixelWidth,
                    snapshot?.Height ?? bitmapImage.PixelHeight,
                    ex);

                // Diagnostics alone is a support channel, not an application one: an app that
                // handles Image.ImageFailed to swap in a fallback got nothing at all, because
                // nothing routed an upload failure into the source's LoadFailed chain. Posted
                // rather than raised, because this method runs on the render thread whenever
                // JALIUM_RENDER_THREAD is on (the default on Windows) and that chain reaches a
                // routed-event raise and a dependency-property write. The notifier deduplicates
                // against the source's latched failure, so a retry-every-frame upload path costs
                // one ImageFailed per failure episode rather than one per frame.
                BitmapDecodeNotifier.PostSourceFailure(imageSource, ex);
            }
        }
        else if (imageSource is WriteableBitmap writeable &&
                 writeable.PixelWidth > 0 && writeable.PixelHeight > 0)
        {
            // WriteableBitmap defaults to straight (non-premultiplied) Bgra32, and
            // neither SetPixel nor WritePixels premultiply, so its buffer is straight
            // in the common case — which is exactly what the bitmap-upload ABI expects.
            // The straight pixels are uploaded verbatim on every backend; the native
            // side premultiplies internally where its blend requires it (D3D12 in
            // UpdatePackedPixels / CreateBitmapFromPixels, Vulkan while packing its
            // replay staging, software blends straight). No managed per-backend
            // compensation is needed. (Genuinely premultiplied Pbgra32 source content
            // remains a separate WriteableBitmap alpha-mode concern.)
            try
            {
                nativeBitmap = _context.CreateBitmapFromPixels(
                    writeable.BackBufferArray,
                    writeable.PixelWidth,
                    writeable.PixelHeight,
                    writeable.BackBufferStride);
            }
            catch (Exception ex)
            {
                ImageDiagnostics.UploadFailed(
                    DescribeImageSource(imageSource),
                    "WriteableBitmap upload",
                    writeable.PixelWidth,
                    writeable.PixelHeight,
                    ex);

                // Same contract as the BitmapImage path above: the application learns about the
                // failure through Image.ImageFailed, on the UI thread, once per failure episode.
                BitmapDecodeNotifier.PostSourceFailure(imageSource, ex);
            }
        }

        else if (imageSource is BitmapSource bitmapSource &&
                 bitmapSource.PixelWidth > 0 && bitmapSource.PixelHeight > 0)
        {
            // ImageBrush also accepts CopyPixels-backed sources such as
            // BitmapSource.Create. Use the shared pixel-format conversion so
            // accelerated path masks do not silently turn these sources blank.
            try
            {
                var snapshot = ImageBrushSampler.GetPixels(bitmapSource, hintPixelWidth, hintPixelHeight, hintCover);
                if (snapshot is not null) nativeBitmap = UploadSnapshot(snapshot);
            }
            catch (Exception ex)
            {
                ImageDiagnostics.UploadFailed(DescribeImageSource(imageSource), "BitmapSource upload",
                    bitmapSource.PixelWidth, bitmapSource.PixelHeight, ex);
                BitmapDecodeNotifier.PostSourceFailure(imageSource, ex);
            }
        }

        if (nativeBitmap != null)
        {
            // The device took these pixels, so whatever refused them earlier has cleared. Releasing
            // the latch here is the other half of the "an upload failure never stops the draw"
            // contract: the render gate ignores an upload-class failure so the retry can happen at
            // all, and this is what makes the retry's success visible — the once-per-episode
            // ImageFailed report re-arms, and ImageSource.LoadFailure stops describing a failure
            // that no longer exists. A decode-class failure is deliberately left alone; see
            // ImageSource.ClearUploadFailure.
            imageSource.ClearUploadFailure();

            var estimatedBytes = EstimateBitmapBytes(nativeBitmap);
            _bitmapCache[imageSource] = new BitmapCacheEntry(
                nativeBitmap,
                estimatedBytes,
                ++_bitmapCacheSequence,
                uploadedGeneration)
            {
                LastFrameUsed = _currentFrameId,
            };
            _bitmapCacheBytes += estimatedBytes;
        }

        return nativeBitmap;
    }

    /// <summary>
    /// Uploads one immutable pixel publication to the GPU, normalizing its channel order first
    /// when the decoder produced something other than BGRA8.
    /// </summary>
    /// <remarks>
    /// <para>The pixels are straight (non-premultiplied) alpha: WIC decodes to 32bppBGRA and
    /// IconHelper's GetDIBits is straight too. The bitmap-upload ABI takes straight alpha
    /// regardless of backend — each native backend premultiplies internally as its blend requires
    /// (D3D12 premultiplies on upload in CreateBitmapFromPixels; Vulkan premultiplies while packing
    /// its replay staging buffer; software blends straight). The managed layer stays
    /// backend-agnostic and hands the raw pixels over as-is.</para>
    /// <para>What it does NOT do is assume the channel order. <c>DecodedImage.Format</c> used to be
    /// discarded at publish time, so an Android/Mali decoder returning RGBA8 was uploaded as if it
    /// were BGRA8 — every image rendered with red and blue swapped, with nothing anywhere saying
    /// so. The format now travels with the pixels and is honoured here.</para>
    /// </remarks>
    private NativeBitmap UploadSnapshot(BitmapPixelSnapshot snapshot)
    {
        if (s_uploadFaultInjector?.Invoke(snapshot) is { } injected)
        {
            throw injected;
        }

        return _context.CreateBitmapFromPixels(
            snapshot.Pixels,
            snapshot.Width,
            snapshot.Height,
            snapshot.Stride,
            snapshot.Format);
    }

    private static Func<BitmapPixelSnapshot, Exception?>? s_uploadFaultInjector;

    /// <summary>
    /// Test seam: makes the native upload of a publication fail, the way a real adapter does.
    /// </summary>
    /// <remarks>
    /// <para>The upload catch is where a black image finally became REPORTABLE — it is the site
    /// that used to be a compiled-out <c>Debug.WriteLine</c> — and it was also the one site nothing
    /// could reach from a test: the fault it handles is VRAM exhaustion, a device-removed frame or
    /// an over-limit texture dimension on a WARP/RDP adapter, none of which a test can provoke on
    /// demand. Reverting both reporting calls in that catch to <c>Debug.WriteLine</c> therefore left
    /// the whole suite green, i.e. the fix's headline site was unpinned. This seam is what a test
    /// stands in for the adapter with.</para>
    /// <para>Deliberately a nullable static consulted only inside <see cref="UploadSnapshot"/>: one
    /// null read per texture upload (not per draw — a cache hit never reaches here), no allocation,
    /// and no way for it to change behaviour unless a test has explicitly installed a fault. It is
    /// never set by framework code.</para>
    /// </remarks>
    internal static Func<BitmapPixelSnapshot, Exception?>? UploadFaultInjector
    {
        get => Volatile.Read(ref s_uploadFaultInjector);
        set => Volatile.Write(ref s_uploadFaultInjector, value);
    }

    private void TrimBitmapCacheIfNeeded()
    {
        // This runs once per render for EVERY drawing context (main window, popups,
        // dock indicators, …) via TrimCacheIfNeeded(), so it is the natural per-frame
        // boundary for the bitmap cache. Entries drawn this frame were stamped with
        // the current _currentFrameId and are protected from eviction below; the id
        // is advanced AFTER trimming so they survive this frame and become evictable
        // next frame. Driving the advance here — rather than from a per-context
        // BeginFrame() call — is what keeps the protection correct for every context
        // without one being forgotten: a context that never advanced the id would
        // match every entry below and silently disable the cache budget forever.
        if (_bitmapCache.Count != 0)
        {
            var bitmapCacheByteBudget = _context.BitmapCacheByteBudget;
            var bitmapCacheCapacity = _context.BitmapCacheCapacity;
            while (_bitmapCache.Count > bitmapCacheCapacity || _bitmapCacheBytes > bitmapCacheByteBudget)
            {
                KeyValuePair<ImageSource, BitmapCacheEntry>? oldest = null;
                foreach (var kvp in _bitmapCache)
                {
                    // Never evict a texture used in the current frame: the render
                    // thread may still be sampling it, and evicting + re-uploading
                    // currently visible bitmaps every frame is exactly the thrash
                    // this guards against.
                    if (kvp.Value.LastFrameUsed == _currentFrameId)
                    {
                        continue;
                    }

                    if (oldest == null || kvp.Value.LastAccessSequence < oldest.Value.Value.LastAccessSequence)
                    {
                        oldest = kvp;
                    }
                }

                if (oldest == null)
                {
                    break;
                }

                RemoveBitmapCacheEntry(oldest.Value.Key, oldest.Value.Value);
            }
        }

        // Advance the per-frame id for the next render. unchecked so the ~2^31-frame
        // wrap is a defined wraparound (worst case: one bitmap redundantly re-uploaded
        // on the wrap frame — no correctness impact).
        unchecked { _currentFrameId++; }
    }

    private void RemoveBitmapCacheEntry(ImageSource key, BitmapCacheEntry entry)
    {
        if (_bitmapCache.Remove(key))
        {
            _bitmapCacheBytes = Math.Max(0, _bitmapCacheBytes - entry.EstimatedBytes);
            entry.Bitmap.Dispose();
        }
    }

    private static long EstimateBitmapBytes(NativeBitmap bitmap)
    {
        // Native bitmaps are stored as RGBA8 textures (4 bytes per pixel).
        return (long)bitmap.Width * bitmap.Height * 4;
    }

    private enum DrawingStateType
    {
        Transform,
        NativeTransform,
        Clip,
        Opacity,
        ViewportOnly
    }

    private readonly struct DrawingState
    {
        public DrawingStateType Type { get; }
        public Point SavedOffset { get; }

        public DrawingState(DrawingStateType type, Point savedOffset)
        {
            Type = type;
            SavedOffset = savedOffset;
        }
    }
}
