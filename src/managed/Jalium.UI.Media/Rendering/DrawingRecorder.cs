using System;
using System.Collections.Generic;
using Jalium.UI.Rendering;

namespace Jalium.UI.Media.Rendering;

/// <summary>
/// <see cref="DrawingContext"/> implementation that captures every draw /
/// push / pop into a command list instead of issuing them live. Produced by
/// <see cref="MediaRenderCacheHost.CreateRecorder"/>, consumed by
/// <see cref="MediaRenderCacheHost.FinishRecord"/>.
/// </summary>
/// <remarks>
/// <para>
/// The recorder mirrors but does not forward to the live drawing context.
/// The ambient <c>Offset</c> is proxied through to the live context. Per-visual
/// caches hide the viewport clip so they remain reusable after scrolling;
/// whole-frame captures track clips to skip invisible subtrees. <c>PushTransform</c> / <c>PushClip</c> /
/// <c>PushOpacity</c> and their <c>Pop</c> counterparts are recorded as
/// commands; they do not mutate the live context at record time. Effects
/// (<c>PushEffect</c> / <c>PopEffect</c>) are likewise recorded.
/// </para>
/// <para>
/// In parallel with command recording the recorder drives a
/// <see cref="BoundsAccumulator"/> that computes the world-space bounding
/// box of everything drawn. The bounds are stored on the committed
/// <see cref="RecordedDrawing"/> and used by <see cref="DrawingReplayer"/> to
/// short-circuit replay when the cached bounds don't intersect the target
/// context's current clip — mostly useful for oversized custom canvases
/// (Jalium.One's NodeCanvas / BlockCanvas) that draw content far outside
/// the visible viewport.
/// </para>
/// <para>
/// Recorders are pooled by the host. After <see cref="Commit"/> returns the
/// caller must release the recorder through the host's
/// <c>FinishRecord</c> entrypoint so its command list is cleared and it is
/// returned to the pool.
/// </para>
/// </remarks>
internal sealed class DrawingRecorder : DrawingContextAdapter,
    IOffsetDrawingContext, IClipBoundsDrawingContext,
    IClipDrawingContext, IOpacityDrawingContext, ITransformDrawingContext,
    IEffectDrawingContext, ICacheableDrawingContext, IAlphaMaskDrawingContext, IBlendDrawingContext
{
    private readonly List<DrawCommand> _commands = new(32);
    private readonly BoundsAccumulator _bounds = new();

    private IOffsetDrawingContext? _offsetProxy;

    // Whole-frame mode (BindWholeFrame): capture the ENTIRE visual tree as a
    // self-contained command list with NO live target — Offset sets are RECORDED
    // as SetOffset commands (so Visual.RenderChildVisualInline's per-child offsets
    // are captured) instead of proxied. Clip culling applies to this frame's
    // tree walk; reusable per-visual recordings remain independent of the clip.
    // Used by the render-thread path (record on UI thread, replay on render thread).
    private bool _wholeFrame;
    private bool _snapshotInputs;
    private bool _simplifyElementEffects;
    private Point _recordedOffset;
    private (bool recording, bool unrecordable) _wholeFrameSavedScope;
    private readonly Stack<(Rect? Clip, bool Transform)> _frameClipStates = new();
    private Rect? _frameClipBounds;
    private int _frameTransformDepth;
    private int _frameEffectDepth;

    /// <summary>
    /// Prepares the recorder for a fresh recording scope. Clears any
    /// residual command / bounds state and snapshots the Core-side ambient
    /// interfaces from <paramref name="target"/> so ambient reads during
    /// user <c>OnRender</c> observe the live render's state.
    /// </summary>
    public void Bind(object target)
    {
        if (_wholeFrame) DrawingContext.EndWholeFrameRecordingScope(_wholeFrameSavedScope);
        ReleaseNestedDrawings();
        _commands.Clear();
        _bounds.Reset();
        ResetFrameClips();
        _offsetProxy = target as IOffsetDrawingContext;
        _wholeFrame = false;
        // A per-visual cache can be created by the pre-show inline frame and
        // reused later by the default D3D12 render worker. Make every retained
        // drawing publication-safe at creation time; otherwise an old mutable
        // PathGeometry remains dispatcher-owned and fails only when a later
        // whole-frame scene graph replays it on the worker. Snapshotting still
        // happens only when this visual is dirty, while clean frames reuse the
        // immutable drawing by reference.
        _snapshotInputs = true;
        _simplifyElementEffects = false;
    }

    /// <summary>
    /// Prepares the recorder to capture an ENTIRE frame (the whole visual tree)
    /// as a self-contained command list with NO live target. Offset sets are
    /// recorded as <c>SetOffset</c> commands (not proxied to a live context), and
    /// viewport clips are tracked for this frame's visual-tree traversal. The
    /// committed frame has no aggregate replay bounds because its per-child
    /// offsets vary. Consumed via <see cref="Commit"/>.
    /// </summary>
    public void BindWholeFrame(bool simplifyElementEffects = false)
    {
        if (_wholeFrame) DrawingContext.EndWholeFrameRecordingScope(_wholeFrameSavedScope);
        ReleaseNestedDrawings();
        _commands.Clear();
        _bounds.Reset();
        _bounds.MarkUnknown();
        ResetFrameClips();
        _offsetProxy = null;
        _wholeFrame = true;
        _snapshotInputs = true;
        _simplifyElementEffects = simplifyElementEffects;
        _recordedOffset = default;
        // Enter the whole-frame recordability scope so call sites that hit
        // un-representable content (via a failed `is RenderTargetDrawingContext`
        // cast) can flag this frame for direct-render fallback.
        _wholeFrameSavedScope = DrawingContext.BeginWholeFrameRecordingScope();
    }

    /// <summary>
    /// Finalizes the current recording and returns an immutable
    /// <see cref="RecordedDrawing"/> with its bounds populated (or null when the
    /// recording contains content whose extent could not be bounded).
    /// </summary>
    public RecordedDrawing Commit()
    {
        // Close the whole-frame recordability scope (no-op for per-visual mode)
        // and learn whether any un-recordable content was seen this frame.
        bool fullyRecordable = !(_wholeFrame
            && DrawingContext.EndWholeFrameRecordingScope(_wholeFrameSavedScope));
        ResetFrameClips();

        if (_commands.Count == 0)
        {
            _offsetProxy = null;
            _bounds.Reset();
            _wholeFrame = false;
            _snapshotInputs = false;
            _simplifyElementEffects = false;
            // An empty-but-unrecordable capture must still force a fallback, so
            // don't return the shared (fully-recordable) Empty in that case.
            return fullyRecordable
                ? RecordedDrawing.Empty
                : new RecordedDrawing(System.Array.Empty<DrawCommand>(), 0, null, fullyRecordable: false);
        }

        var arr = DrawCommandBuffer.CopyFrom(_commands);
        // Whole-frame captures span many per-child offsets, so the accumulator's
        // single bounds rect is meaningless (it ignores SetOffset) — null it to
        // disable the replay-time AABB short-circuit and replay everything.
        var drawingBounds = _wholeFrame ? (Rect?)null : _bounds.GetBounds();

        _commands.Clear();
        _bounds.Reset();
        _offsetProxy = null;
        _wholeFrame = false;
        _snapshotInputs = false;
        _simplifyElementEffects = false;

        return new RecordedDrawing(arr, arr.Length, drawingBounds, fullyRecordable, ownsNestedReferences: true);
    }

    /// <summary>
    /// Alternate release path for recorders that are abandoned without a
    /// successful <see cref="Commit"/> (e.g. the caller threw).
    /// </summary>
    public void Reset()
    {
        // Close the whole-frame scope if we were abandoned mid-capture.
        if (_wholeFrame) DrawingContext.EndWholeFrameRecordingScope(_wholeFrameSavedScope);
        ReleaseNestedDrawings();
        _commands.Clear();
        _bounds.Reset();
        ResetFrameClips();
        _offsetProxy = null;
        _wholeFrame = false;
        _snapshotInputs = false;
        _simplifyElementEffects = false;
    }

    // ── Ambient-state proxies ────────────────────────────────────────────

    Point IOffsetDrawingContext.Offset
    {
        get => _wholeFrame ? _recordedOffset : (_offsetProxy?.Offset ?? default);
        set
        {
            if (_wholeFrame)
            {
                // Record the absolute per-child offset so replay re-applies it.
                _recordedOffset = value;
                _commands.Add(DrawCommand.SetOffsetCmd(value));
            }
            else if (_offsetProxy != null)
            {
                _offsetProxy.Offset = value;
            }
        }
    }

    // Per-visual OnRender caches MUST remain clip-independent: recording only the
    // currently visible text lines would leave blank content after scrolling.
    // A whole-frame capture instead belongs to one layout/offset snapshot and is
    // rebuilt on the next scroll. Exposing its clips lets Visual skip offscreen
    // subtrees before allocating/replaying commands for every expanded tree row.
    // Axis-aligned transforms map the clip into the new drawing space. Only
    // unsupported transforms and effects defer culling to the replay backend.
    Rect? IClipBoundsDrawingContext.CurrentClipBounds =>
        _wholeFrame && _frameTransformDepth == 0 && _frameEffectDepth == 0
            ? _frameClipBounds
            : null;

    /// <summary>
    /// Appends an immutable drawing as one retained scene-graph node. Nested
    /// visual caches keep their own commands instead of copying them into each
    /// dirty parent (for example an editor's static minimap under its caret).
    /// </summary>
    internal bool TryAppendRecordedDrawing(RecordedDrawing drawing)
    {
        if (!_wholeFrame && !drawing.IsFullyRecordable)
        {
            return false;
        }

        if (!drawing.IsFullyRecordable)
        {
            DrawingContext.MarkCurrentFrameUnrecordable();
        }
        if (drawing.Count != 0)
        {
            if (!_wholeFrame)
            {
                if (drawing.Bounds is Rect bounds) _bounds.AccumulateRect(bounds);
                else _bounds.MarkUnknown();
            }
            drawing.Retain();
            _commands.Add(DrawCommand.RecordedDrawingCmd(drawing));
        }
        return true;
    }

    private void ReleaseNestedDrawings()
    {
        foreach (var command in _commands)
            if (command.Kind == DrawCommandKind.DrawRecordedDrawing)
                DrawingLifetime.Release(command.A);
    }

    // ── Whole-frame freeze-clone (increment 3) ──────────────────────────
    // On the whole-frame (render-thread) path, mutable live payloads (gradient/
    // image brushes, transforms, video bitmaps) are snapshotted at record time
    // so a later UI-thread mutation can't corrupt an in-flight replay on the
    // render thread. Immutable / pooled inputs (SolidColorBrush, simple Pen,
    // FormattedText) are already value-snapshotted by DrawingObjectPool and pass
    // through untouched. No-op on the default per-visual path (zero added cost).
    private Brush? SnapBrush(Brush? b) => _snapshotInputs ? DrawInputSnapshotter.SnapshotBrush(b) : b;
    private Brush? SnapBrush(Brush? brush, Rect bounds)
    {
        if (brush is CssLayeredBackgroundBrush layers)
        {
            var bottom = SnapBrush(layers.Bottom, bounds);
            var top = SnapBrush(layers.Top, bounds);
            return new CssLayeredBackgroundBrush
                {
                    Bottom = bottom,
                    Top = top,
                    Opacity = layers.Opacity,
                    SnapshotBlendMode = layers.BlendMode,
                };
        }
        if (brush?.CssImageLayout is { } layout &&
            bounds.Width > 0 && bounds.Height > 0)
            brush = Jalium.UI.Styling.CssImageLayout.ResolveBrush(brush, bounds.Width, bounds.Height);
        return SnapBrush(brush);
    }
    private Pen? SnapPen(Pen? p, Rect? bounds = null) => _snapshotInputs ? DrawInputSnapshotter.SnapshotPen(p, bounds) : p;
    private Transform SnapTransform(Transform t) => _snapshotInputs ? DrawInputSnapshotter.SnapshotTransform(t) : t;
    private Geometry SnapGeometry(Geometry g) => _snapshotInputs ? DrawInputSnapshotter.SnapshotGeometry(g) : g;
    private ImageSource SnapImage(ImageSource i) => _snapshotInputs ? DrawInputSnapshotter.SnapshotImage(i) : i;

    // ── Draw calls ──────────────────────────────────────────────────────
    //
    // Each Draw* method canonicalises its Brush / Pen / FormattedText
    // arguments through DrawingObjectPool before recording, then extends
    // the bounds accumulator with the draw's local-space extent (pen
    // thickness half-spilled on each side for stroked primitives).

    public override void DrawLine(Pen pen, Point point0, Point point1)
    {
        var paintBounds = new Rect(Math.Min(point0.X, point1.X), Math.Min(point0.Y, point1.Y),
            Math.Abs(point1.X - point0.X), Math.Abs(point1.Y - point0.Y));
        if (GradientPaintCoordinates.IsCssImage(pen.Brush)) paintBounds.Inflate(pen.Thickness / 2, pen.Thickness / 2);
        var canonicalPen = SnapPen(DrawingObjectPool.CanonicalizePen(pen)!, paintBounds)!;
        _commands.Add(DrawCommand.Line(canonicalPen, point0, point1));

        var minX = Math.Min(point0.X, point1.X);
        var minY = Math.Min(point0.Y, point1.Y);
        var maxX = Math.Max(point0.X, point1.X);
        var maxY = Math.Max(point0.Y, point1.Y);
        _bounds.AccumulateRect(
            new Rect(minX, minY, maxX - minX, maxY - minY),
            strokeSlop: StrokeSlop(canonicalPen));
    }

    public override void DrawRectangle(Brush? brush, Pen? pen, Rect rectangle)
    {
        var canonicalBrush = SnapBrush(DrawingObjectPool.CanonicalizeBrush(brush), rectangle);
        var canonicalPen = SnapPen(DrawingObjectPool.CanonicalizePen(pen), GradientPaintCoordinates.StrokeBounds(pen?.Brush, rectangle, pen?.Thickness ?? 0));
        _commands.Add(DrawCommand.Rectangle(canonicalBrush, canonicalPen, rectangle));
        _bounds.AccumulateRect(rectangle, StrokeSlop(canonicalPen));
    }

    public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rectangle, double radiusX, double radiusY)
    {
        var canonicalBrush = SnapBrush(DrawingObjectPool.CanonicalizeBrush(brush), rectangle);
        var canonicalPen = SnapPen(DrawingObjectPool.CanonicalizePen(pen), GradientPaintCoordinates.StrokeBounds(pen?.Brush, rectangle, pen?.Thickness ?? 0));
        _commands.Add(DrawCommand.RoundedRectangle(canonicalBrush, canonicalPen, rectangle, radiusX, radiusY));
        _bounds.AccumulateRect(rectangle, StrokeSlop(canonicalPen));
    }

    public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rectangle, CornerRadius cornerRadius)
    {
        // Avoid the base-class fast-path that calls DrawRectangle /
        // DrawGeometry and loses the "this was originally a rounded rect
        // with a CornerRadius" intent. Record the high-level call verbatim
        // so replay re-dispatches to the target context's own fast paths.
        var canonicalBrush = SnapBrush(DrawingObjectPool.CanonicalizeBrush(brush), rectangle);
        var canonicalPen = SnapPen(DrawingObjectPool.CanonicalizePen(pen), GradientPaintCoordinates.StrokeBounds(pen?.Brush, rectangle, pen?.Thickness ?? 0));
        _commands.Add(DrawCommand.RoundedRectangleCorner(canonicalBrush, canonicalPen, rectangle, cornerRadius));
        _bounds.AccumulateRect(rectangle, StrokeSlop(canonicalPen));
    }

    public override void DrawContentBorder(Brush? fillBrush, Pen? strokePen, Rect rectangle,
        double bottomLeftRadius, double bottomRightRadius)
    {
        var canonicalFill = SnapBrush(DrawingObjectPool.CanonicalizeBrush(fillBrush), rectangle);
        var canonicalStroke = SnapPen(DrawingObjectPool.CanonicalizePen(strokePen), GradientPaintCoordinates.StrokeBounds(strokePen?.Brush, rectangle, strokePen?.Thickness ?? 0));
        _commands.Add(DrawCommand.ContentBorder(canonicalFill, canonicalStroke, rectangle, bottomLeftRadius, bottomRightRadius));
        _bounds.AccumulateRect(rectangle, StrokeSlop(canonicalStroke));
    }

    public override void DrawEllipse(Brush? brush, Pen? pen, Point center, double radiusX, double radiusY)
    {
        var canonicalBrush = SnapBrush(DrawingObjectPool.CanonicalizeBrush(brush),
            new Rect(center.X - radiusX, center.Y - radiusY, 2 * radiusX, 2 * radiusY));
        var canonicalPen = SnapPen(DrawingObjectPool.CanonicalizePen(pen), GradientPaintCoordinates.StrokeBounds(pen?.Brush, new Rect(center.X-radiusX, center.Y-radiusY, 2*radiusX, 2*radiusY), pen?.Thickness ?? 0));
        _commands.Add(DrawCommand.Ellipse(canonicalBrush, canonicalPen, center, radiusX, radiusY));
        var rect = new Rect(center.X - radiusX, center.Y - radiusY, 2 * radiusX, 2 * radiusY);
        _bounds.AccumulateRect(rect, StrokeSlop(canonicalPen));
    }

    public override void DrawPoints(Brush? brush, ReadOnlySpan<Point> centers, double radius)
    {
        if (brush is null || centers.IsEmpty || !(radius > 0))
        {
            return;
        }

        // Materialise the span so the command can live past the caller's
        // stack frame. Canonicalise the brush so replay hits the native
        // brush cache; the array is owned outright by the recorded command.
        var canonicalBrush = SnapBrush(DrawingObjectPool.CanonicalizeBrush(brush)!, new Rect(0, 0, 2*radius, 2*radius))!;
        var snapshot = centers.ToArray();
        _commands.Add(DrawCommand.Points(canonicalBrush, snapshot, radius));

        // Accumulate bounds: union of all (centre ± radius) rects. For a
        // dense grid this is still O(points), but the alternative — losing
        // bounds and disabling AABB cull — is worse when the batch fills
        // most of the viewport anyway.
        for (int i = 0; i < snapshot.Length; i++)
        {
            var p = snapshot[i];
            _bounds.AccumulateRect(
                new Rect(p.X - radius, p.Y - radius, 2 * radius, 2 * radius));
        }
    }

    public override void DrawLines(Pen pen, ReadOnlySpan<Point> endpoints)
    {
        if (pen is null || endpoints.Length < 2)
        {
            return;
        }

        if (_snapshotInputs && GradientPaintCoordinates.IsCssImage(pen.Brush))
        {
            for (var i = 0; i + 1 < endpoints.Length; i += 2) DrawLine(pen, endpoints[i], endpoints[i + 1]);
            return;
        }

        var canonicalPen = SnapPen(DrawingObjectPool.CanonicalizePen(pen)!)!;
        var snapshot = endpoints.ToArray();
        _commands.Add(DrawCommand.Lines(canonicalPen, snapshot));

        // Bounds: AABB of all endpoints + pen-half-thickness slop.
        var slop = StrokeSlop(canonicalPen);
        var pairs = snapshot.Length / 2;
        for (int i = 0; i < pairs; i++)
        {
            var a = snapshot[2 * i];
            var b = snapshot[2 * i + 1];
            var minX = Math.Min(a.X, b.X);
            var minY = Math.Min(a.Y, b.Y);
            var maxX = Math.Max(a.X, b.X);
            var maxY = Math.Max(a.Y, b.Y);
            _bounds.AccumulateRect(
                new Rect(minX, minY, maxX - minX, maxY - minY),
                slop);
        }
    }

    public override void DrawText(FormattedText formattedText, Point origin)
    {
        if (Jalium.UI.Styling.CssFontFaces.IsBlocked(formattedText.FontFamily)) return;
        var canonical = DrawingObjectPool.CanonicalizeFormattedText(formattedText, _snapshotInputs);
        _commands.Add(DrawCommand.Text(canonical, origin));

        // Text layout bounds aren't known until DirectWrite lays out the
        // glyphs. Use the wrap box (MaxTextWidth × MaxTextHeight) as a
        // conservative upper bound. If the wrap box is effectively
        // unlimited, bounds are unknowable — bail out cleanly so the
        // Drawing disables replay-time AABB culling for this recording.
        var w = canonical.MaxTextWidth;
        var h = canonical.MaxTextHeight;
        const double UnboundedTextThreshold = 1e6;
        if (double.IsInfinity(w) || double.IsNaN(w) || w > UnboundedTextThreshold ||
            double.IsInfinity(h) || double.IsNaN(h) || h > UnboundedTextThreshold)
        {
            _bounds.MarkUnknown();
        }
        else
        {
            _bounds.AccumulateRect(new Rect(origin.X, origin.Y, w, h));
        }
    }

    public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry)
        => DrawGeometry(brush, pen, geometry, EdgeMode.Unspecified);

    public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry, EdgeMode edgeMode)
    {
        var canonicalBrush = DrawingObjectPool.CanonicalizeBrush(brush);
        canonicalBrush = canonicalBrush?.CssGradientLayout is not null
            ? SnapBrush(canonicalBrush, geometry.Bounds)
            : SnapBrush(canonicalBrush);
        Rect? paintBounds = null;
        if (_snapshotInputs && pen is { Brush: GradientBrush { CssImageLayout: not null } gradient })
        {
            var bounds = geometry.Bounds;
            if (geometry is LineGeometry)
                bounds.Inflate(pen.Thickness / 2, pen.Thickness / 2);
            else
                bounds = GradientPaintCoordinates.StrokeBounds(gradient, bounds, pen.Thickness);
            paintBounds = bounds;
        }
        var canonicalPen = SnapPen(DrawingObjectPool.CanonicalizePen(pen), paintBounds);
        var capturedGeometry = SnapGeometry(geometry);
        _commands.Add(DrawCommand.GeometryCmd(canonicalBrush, canonicalPen, capturedGeometry, edgeMode));
        if (!_wholeFrame)
            _bounds.AccumulateRect(capturedGeometry.Bounds, StrokeSlop(canonicalPen));
    }

    public override void SetShapeType(int type, float exponent)
    {
        // Record the shape-type state so a replay reproduces the SuperEllipse
        // intent in draw order (Border sets it before its rounded-rect fill,
        // then resets to 0). No bounds contribution — it draws nothing.
        _commands.Add(DrawCommand.SetShapeTypeCmd(type, exponent));
    }


    public override void DrawImage(ImageSource imageSource, Rect rectangle)
    {
        _commands.Add(DrawCommand.Image(SnapImage(imageSource), rectangle, BitmapScalingMode.Unspecified));
        _bounds.AccumulateRect(rectangle);
    }

    public override void DrawImage(ImageSource imageSource, Rect rectangle, BitmapScalingMode scalingMode)
    {
        _commands.Add(DrawCommand.Image(SnapImage(imageSource), rectangle, scalingMode));
        _bounds.AccumulateRect(rectangle);
    }

    public override void DrawBackdropEffect(Rect rectangle, IBackdropEffect effect, CornerRadius cornerRadius)
    {
        // KNOWN LIMITATION (render-thread path): IBackdropEffect / IEffect (here and in
        // PushEffect/ApplyElementEffect) are recorded BY REFERENCE — they have no generic
        // value-clone. A static effect replays correctly; an ANIMATED effect (e.g. a blur-
        // radius tween) read on the render thread while the UI thread mutates it can show a
        // 1-frame torn value. Not a crash/freeze. Per-effect-type snapshotting is a follow-up;
        // until then animated effects are best used with JALIUM_RENDER_THREAD off.
        _commands.Add(DrawCommand.BackdropEffect(effect, rectangle, cornerRadius));
        _bounds.AccumulateRect(rectangle);
    }

    public override void DrawLiquidGlass(LiquidGlassParameters parameters)
    {
        // The caller owns the LiquidGlassParameters instance they pass in,
        // and is free to mutate or reuse it across frames. Record a private
        // copy so a subsequent OnRender that rebuilds / mutates the caller's
        // object can't corrupt a replay that still references this command.
        // Neighbor data is likewise cloned — on the capture path Border.cs
        // fills a stackalloc'd span whose lifetime ends with OnRender.
        var captured = new LiquidGlassParameters
        {
            Rectangle = parameters.Rectangle,
            CornerRadius = parameters.CornerRadius,
            BlurRadius = parameters.BlurRadius,
            RefractionAmount = parameters.RefractionAmount,
            ChromaticAberration = parameters.ChromaticAberration,
            TintR = parameters.TintR,
            TintG = parameters.TintG,
            TintB = parameters.TintB,
            TintOpacity = parameters.TintOpacity,
            LightX = parameters.LightX,
            LightY = parameters.LightY,
            HighlightBoost = parameters.HighlightBoost,
            ShapeType = parameters.ShapeType,
            ShapeExponent = parameters.ShapeExponent,
            NeighborCount = parameters.NeighborCount,
            FusionRadius = parameters.FusionRadius,
            NeighborData = parameters.NeighborData is { } src
                ? (float[])src.Clone()
                : null,
        };
        _commands.Add(DrawCommand.LiquidGlass(captured));
        _bounds.AccumulateRect(captured.Rectangle);
    }

    // ── State stack ─────────────────────────────────────────────────────

    public override void PushTransform(Transform transform)
    {
        _commands.Add(DrawCommand.PushTransformCmd(SnapTransform(transform)));
        if (!_wholeFrame) _bounds.PushTransform(transform);
        PushFrameTransform(transform.Value);
    }

    public override void PushClip(Geometry clipGeometry)
    {
        if (_snapshotInputs && clipGeometry is RectangleGeometry
            {
                IsFrozen: false,
                Transform: null,
                BoundsClipEdges: ClipEdges.All,
                HasPerCornerRadii: false,
                RadiusX: 0,
                RadiusY: 0
            } rectangle)
        {
            PushRectangleClip(rectangle.Rect);
            return;
        }

        var capturedGeometry = SnapGeometry(clipGeometry);
        _commands.Add(DrawCommand.PushClipCmd(capturedGeometry));
        TrackClip(capturedGeometry, default);
    }

    internal override void PushRectangleClip(Rect bounds)
    {
        _commands.Add(DrawCommand.PushRectangleClipCmd(bounds));
        TrackClip(null, bounds);
    }

    private void TrackClip(Geometry? geometry, Rect rectangle)
    {
        if (!_wholeFrame)
        {
            _bounds.PushClip(geometry?.Bounds ?? rectangle);
            return;
        }

        PushFrameClipState();
        if (_frameTransformDepth == 0 &&
            geometry is not RectangleGeometry { BoundsClipEdges: not ClipEdges.All })
        {
            // Clips and child offsets use the same absolute managed coordinates.
            // A partial-edge layout clip cannot be represented by its finite
            // geometry bounds; retain the ancestor clip in that case.
            var bounds = geometry?.Bounds ?? rectangle;
            var clip = bounds.IsEmpty ? Rect.Empty : new Rect(
                bounds.X + _recordedOffset.X, bounds.Y + _recordedOffset.Y,
                bounds.Width, bounds.Height);
            _frameClipBounds = _frameClipBounds is Rect parent
                ? Rect.Intersect(parent, clip)
                : clip;
        }
    }

    public override void PushOpacity(double opacity)
    {
        _commands.Add(DrawCommand.PushOpacityCmd(opacity));
        if (!_wholeFrame) _bounds.PushOpacity();
        PushFrameClipState();
    }

    public override void Pop()
    {
        _commands.Add(DrawCommand.PopCmd());
        if (!_wholeFrame) _bounds.Pop();
        if (_wholeFrame && _frameClipStates.TryPop(out var state))
        {
            _frameClipBounds = state.Clip;
            if (state.Transform) _frameTransformDepth--;
        }
    }

    public override void PushEffect(IEffect effect, Rect captureBounds)
    {
        _commands.Add(DrawCommand.PushEffectCmd(effect, captureBounds));
        if (_wholeFrame) _frameEffectDepth++;
        // The captureBounds parameter tells us exactly how much area the
        // offscreen capture will cover, so contribute it directly. The
        // effect may expand that (shadow / glow padding) but callers are
        // expected to include effect padding in captureBounds already
        // (see Visual.RenderDirect where it adds eff.EffectPadding to the
        // element's size before BeginEffectCapture).
        _bounds.AccumulateRect(captureBounds);
    }

    public override void PopEffect()
    {
        _commands.Add(DrawCommand.PopEffectCmd());
        if (_wholeFrame && _frameEffectDepth > 0) _frameEffectDepth--;
        // PushEffect/PopEffect live on a separate stack from PushTransform
        // / PushClip / PushOpacity — they don't go through Pop(), so no
        // bounds-stack pop is needed here.
    }

    // ── Ambient typed-interface impls (whole-frame recording) ───────────
    // RenderDirect / RenderChildVisualInline apply per-element opacity, render
    // transform (around an origin), and element effects through these typed
    // interfaces (guarded by `is IXxxDrawingContext`). A recorder lacking them
    // would silently DROP those operations. PushOpacity(double) / PushClip(Geometry)
    // / Pop() are already provided by the base DrawingContext overrides above;
    // only the members below are new. Harmless in per-visual mode (never called).

    bool IEffectDrawingContext.IsElementEffectCaptureEnabled =>
        !_simplifyElementEffects;

    bool IEffectDrawingContext.SupportsCssShadowLayers => !_simplifyElementEffects;

    bool IEffectDrawingContext.SupportsCssTextShadowsOnly => !_simplifyElementEffects;

    bool IAlphaMaskDrawingContext.SupportsAlphaMasks => true;
    bool IBlendDrawingContext.SupportsBlendModes=>true;
    void IBlendDrawingContext.BeginBlendCapture(Rect bounds)
    {
        _commands.Add(DrawCommand.BeginBlendCaptureCmd(bounds));_bounds.MarkUnknown();if(_wholeFrame)_frameEffectDepth++;
    }
    void IBlendDrawingContext.EndBlendCapture()
    {
        _commands.Add(DrawCommand.EndBlendCaptureCmd());if(_wholeFrame&&_frameEffectDepth>0)_frameEffectDepth--;
    }
    void IBlendDrawingContext.CompositeBlendCapture(CssBlendMode mode,Rect bounds)=>_commands.Add(DrawCommand.CompositeBlendCaptureCmd(mode,bounds));
    double IAlphaMaskDrawingContext.AlphaMaskRasterScale => (_offsetProxy as IAlphaMaskDrawingContext)?.AlphaMaskRasterScale ?? 1;
    double IAlphaMaskDrawingContext.AlphaMaskTransformScale => _wholeFrame ? _bounds.RasterScale : 1;
    void IAlphaMaskDrawingContext.BeginAlphaMaskCapture(Rect bounds)
    {
        _commands.Add(DrawCommand.BeginAlphaMaskCaptureCmd(bounds));
        _bounds.MarkUnknown();
        if (_wholeFrame) _frameEffectDepth++;
    }
    void IAlphaMaskDrawingContext.EndAlphaMaskCapture()
    {
        _commands.Add(DrawCommand.EndAlphaMaskCaptureCmd());
        if (_wholeFrame && _frameEffectDepth > 0) _frameEffectDepth--;
    }
    void IAlphaMaskDrawingContext.ApplyAlphaMask(byte[] coverage, int width, int height, Rect maskBounds, Rect captureBounds)
        => _commands.Add(DrawCommand.ApplyAlphaMaskCmd(coverage, width, height, maskBounds, captureBounds));

    void IEffectDrawingContext.ApplyCssTextShadowsOnly(IEffect shadows,
        float x, float y, float w, float h, float captureOriginX, float captureOriginY) =>
        _commands.Add(DrawCommand.ApplyCssTextShadowsOnlyCmd(shadows,
            x, y, w, h, captureOriginX, captureOriginY));

    void IEffectDrawingContext.PaintCssShadowLayers(IEffect shadows, bool inset,
        float x, float y, float w, float h,
        float topLeftX, float topLeftY, float topRightX, float topRightY,
        float bottomRightX, float bottomRightY, float bottomLeftX, float bottomLeftY,
        Thickness borderThickness) =>
        _commands.Add(DrawCommand.PaintCssShadowLayersCmd(shadows, inset, x, y, w, h,
            topLeftX, topLeftY, topRightX, topRightY,
            bottomRightX, bottomRightY, bottomLeftX, bottomLeftY, borderThickness));

    void IOpacityDrawingContext.PopOpacity() => Pop();

    void ITransformDrawingContext.PushTransform(Transform transform, double originX, double originY)
    {
        if (originX != 0 || originY != 0)
        {
            // Compose T(-origin) * transform * T(+origin) — identical to
            // RenderTargetDrawingContext so replay reproduces it exactly.
            var m = transform.Value;
            var pre = new Matrix(1, 0, 0, 1, -originX, -originY);
            var post = new Matrix(1, 0, 0, 1, originX, originY);
            PushTransform(new MatrixTransform(Matrix.Multiply(Matrix.Multiply(pre, m), post)));
        }
        else
        {
            PushTransform(transform);
        }
    }

    void ITransformDrawingContext.PopTransform() => Pop();

    void IEffectDrawingContext.BeginEffectCapture(float x, float y, float w, float h)
    {
        _commands.Add(DrawCommand.BeginEffectCaptureCmd(x, y, w, h));
        if (_wholeFrame) _frameEffectDepth++;
    }

    void IEffectDrawingContext.EndEffectCapture()
    {
        _commands.Add(DrawCommand.EndEffectCaptureCmd());
        if (_wholeFrame && _frameEffectDepth > 0) _frameEffectDepth--;
    }

    void IEffectDrawingContext.ApplyElementEffect(IEffect effect, float x, float y, float w, float h,
        float captureOriginX, float captureOriginY,
        float cornerTL, float cornerTR, float cornerBR, float cornerBL) =>
        _commands.Add(DrawCommand.ApplyElementEffectCmd(effect, x, y, w, h,
            captureOriginX, captureOriginY, cornerTL, cornerTR, cornerBR, cornerBL));

    void IEffectDrawingContext.ApplyElementEffectElliptical(IEffect effect,
        float x, float y, float w, float h, float captureOriginX, float captureOriginY,
        float topLeftX, float topLeftY, float topRightX, float topRightY,
        float bottomRightX, float bottomRightY, float bottomLeftX, float bottomLeftY) =>
        _commands.Add(DrawCommand.ApplyElementEffectEllipticalCmd(effect, x, y, w, h,
            captureOriginX, captureOriginY,
            topLeftX, topLeftY, topRightX, topRightY,
            bottomRightX, bottomRightY, bottomLeftX, bottomLeftY));

    void IEffectDrawingContext.ApplyElementEffectEllipticalWithBorder(IEffect effect,
        float x, float y, float w, float h, float captureOriginX, float captureOriginY,
        float topLeftX, float topLeftY, float topRightX, float topRightY,
        float bottomRightX, float bottomRightY, float bottomLeftX, float bottomLeftY,
        Thickness borderThickness) =>
        _commands.Add(DrawCommand.ApplyElementEffectEllipticalWithBorderCmd(effect, x, y, w, h,
            captureOriginX, captureOriginY,
            topLeftX, topLeftY, topRightX, topRightY,
            bottomRightX, bottomRightY, bottomLeftX, bottomLeftY, borderThickness));

    // ── Lifecycle ───────────────────────────────────────────────────────

    /// <summary>
    /// No-op. The recorder's lifecycle is driven by
    /// <see cref="MediaRenderCacheHost.FinishRecord"/>, not <c>IDisposable</c>.
    /// </summary>
    public override void Close()
    {
        // Intentionally empty. The host owns the commit/pool handshake.
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private void PushFrameTransform(Matrix matrix)
    {
        if (!_wholeFrame) return;
        // Rotation/skew require a conservative polygon bound. Keep their
        // established fallback; zoom/pan use invertible axis-aligned matrices.
        bool unsupported = _frameTransformDepth != 0 || matrix.M12 != 0 || matrix.M21 != 0
            || matrix.M11 == 0 || matrix.M22 == 0
            || !double.IsFinite(matrix.M11) || !double.IsFinite(matrix.M22)
            || !double.IsFinite(matrix.OffsetX) || !double.IsFinite(matrix.OffsetY);
        PushFrameClipState(transform: unsupported);
        if (unsupported || _frameClipBounds is not Rect clip) return;
        // Replay conjugates the local matrix around the managed Offset. Undo
        // that same transform on the ancestor clip before testing descendants.
        double left = (clip.Left - _recordedOffset.X - matrix.OffsetX) / matrix.M11 + _recordedOffset.X;
        double right = (clip.Right - _recordedOffset.X - matrix.OffsetX) / matrix.M11 + _recordedOffset.X;
        double top = (clip.Top - _recordedOffset.Y - matrix.OffsetY) / matrix.M22 + _recordedOffset.Y;
        double bottom = (clip.Bottom - _recordedOffset.Y - matrix.OffsetY) / matrix.M22 + _recordedOffset.Y;
        _frameClipBounds = double.IsFinite(left) && double.IsFinite(right) && double.IsFinite(top) && double.IsFinite(bottom)
            ? new Rect(Math.Min(left, right), Math.Min(top, bottom), Math.Abs(right - left), Math.Abs(bottom - top))
            : null;
    }

    private void PushFrameClipState(bool transform = false)
    {
        if (!_wholeFrame) return;
        _frameClipStates.Push((_frameClipBounds, transform));
        if (transform) _frameTransformDepth++;
    }

    private void ResetFrameClips()
    {
        _frameClipStates.Clear();
        _frameClipBounds = null;
        _frameTransformDepth = 0;
        _frameEffectDepth = 0;
    }

    private static double StrokeSlop(Pen? pen) =>
        pen is null ? 0 : Math.Max(0, pen.Thickness) / 2.0;
}
