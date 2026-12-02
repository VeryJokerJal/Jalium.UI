using Jalium.UI.Styling;

namespace Jalium.UI.Media.Rendering;

/// <summary>
/// Replays a <see cref="RecordedDrawing"/> onto a live <see cref="DrawingContext"/>.
/// The observable effect of <c>Replay(drawing, target)</c> is indistinguishable
/// from re-running the original <c>OnRender</c> body against <paramref name="target"/>,
/// except that no user code runs, no temporary brushes / pens / geometries
/// are allocated, and the command buffer is iterated in order.
/// </summary>
/// <remarks>
/// Replay never invokes the base-class fallback paths on <see cref="DrawingContext"/>
/// that decompose a rounded rectangle or content border into geometry —
/// recording preserved the high-level intent precisely so the target's
/// concrete override (typically the optimized GPU path in
/// <c>RenderTargetDrawingContext</c>) can handle it.
/// </remarks>
internal static class DrawingReplayer
{
    public static void Replay(RecordedDrawing drawing, DrawingContext target)
    {
        // Custom draw targets can invalidate/release their visual cache from a
        // callback. Borrow the root until replay is complete; it owns every
        // nested drawing, so recursive replay needs no additional references.
        drawing.Retain();
        try { ReplayCore(drawing, target); }
        finally { drawing.Release(); }
    }

    private static void ReplayCore(RecordedDrawing drawing, DrawingContext target)
    {
        if (drawing.Count == 0)
        {
            return;
        }

        // AABB short-circuit. When the drawing knows its own recorded
        // bounds AND the target exposes both its current clip bounds and
        // offset, we can skip the entire replay if the element's world
        // bounds no longer intersect the active clip.
        //
        // Coordinate-system reconciliation:
        //   - drawing.Bounds is in the recorder's local "drawing" space
        //     (the same space OnRender uses, i.e. ignoring
        //     IOffsetDrawingContext.Offset). The recorder's transform
        //     stack was applied, but its offsetProxy was not — the offset
        //     is a pure translation applied by the backend when draws are
        //     actually issued.
        //   - target.CurrentClipBounds is in managed world space
        //     ("design coord + accumulated translate"). It returns null
        //     when a non-translate native transform is active, which is
        //     exactly when drawing.Bounds could no longer be safely
        //     translated by Offset alone — so the null guard is also a
        //     correctness guard.
        //   - target.Offset is the pure-translation component the backend
        //     will apply to subsequent draws.
        //
        // Adding target.Offset to drawing.Bounds therefore yields the
        // world rect that replay is about to render into, directly
        // comparable to CurrentClipBounds.
        if (drawing.Bounds.HasValue &&
            target is IClipBoundsDrawingContext clipBoundsTarget &&
            clipBoundsTarget.CurrentClipBounds is Rect clip &&
            target is IOffsetDrawingContext offsetTarget)
        {
            var db = drawing.Bounds.Value;
            if (!db.IsEmpty)
            {
                var offs = offsetTarget.Offset;
                var world = new Rect(db.X + offs.X, db.Y + offs.Y, db.Width, db.Height);
                if (!world.IntersectsWith(clip))
                {
                    return;
                }
            }
        }

        var cmds = drawing.Commands;
        var count = drawing.Count;
        IAlphaMaskDrawingContext? completedMask = null;
        IBlendDrawingContext? completedBlend = null;
        Stack<(DrawCommandKind Kind, object? Target)>? captureScopes = null;
        object? EndCapture(DrawCommandKind kind)
        {
            if (captureScopes is not { Count: > 0 }) return null;
            if (captureScopes.Peek().Kind != kind)
                throw new InvalidOperationException("Unbalanced compositing capture commands.");
            var scope = captureScopes.Pop();
            switch (scope.Kind)
            {
                case DrawCommandKind.BeginBlendCapture:
                    (scope.Target as IBlendDrawingContext)?.EndBlendCapture(); break;
                case DrawCommandKind.BeginAlphaMaskCapture:
                    (scope.Target as IAlphaMaskDrawingContext)?.EndAlphaMaskCapture(); break;
                case DrawCommandKind.BeginEffectCapture:
                    (scope.Target as IEffectDrawingContext)?.EndEffectCapture(); break;
            }
            return scope.Target;
        }

        try
        {
        for (int i = 0; i < count; i++)
        {
            ref readonly var c = ref cmds[i];
            switch (c.Kind)
            {
                case DrawCommandKind.DrawLine:
                    target.DrawLine(
                        (Pen)c.A!,
                        new Point(c.V0, c.V1),
                        new Point(c.V2, c.V3));
                    break;

                case DrawCommandKind.DrawRectangle:
                    target.DrawRectangle(
                        (Brush?)c.A,
                        (Pen?)c.B,
                        new Rect(c.V0, c.V1, c.V2, c.V3));
                    break;

                case DrawCommandKind.DrawRoundedRectangle:
                    target.DrawRoundedRectangle(
                        (Brush?)c.A,
                        (Pen?)c.B,
                        new Rect(c.V0, c.V1, c.V2, c.V3),
                        c.V4, c.V5);
                    break;

                case DrawCommandKind.DrawRoundedRectangleCorner:
                    target.DrawRoundedRectangle(
                        (Brush?)c.A,
                        (Pen?)c.B,
                        new Rect(c.V0, c.V1, c.V2, c.V3),
                        new CornerRadius(c.V4, c.V5, c.V6, c.V7));
                    break;

                case DrawCommandKind.DrawContentBorder:
                    target.DrawContentBorder(
                        (Brush?)c.A,
                        (Pen?)c.B,
                        new Rect(c.V0, c.V1, c.V2, c.V3),
                        c.V4, c.V5);
                    break;

                case DrawCommandKind.DrawEllipse:
                    target.DrawEllipse(
                        (Brush?)c.A,
                        (Pen?)c.B,
                        new Point(c.V0, c.V1),
                        c.V2, c.V3);
                    break;

                case DrawCommandKind.DrawPoints:
                    target.DrawPoints(
                        (Brush)c.A!,
                        ((Point[])c.C!).AsSpan(),
                        c.V0);
                    break;

                case DrawCommandKind.DrawLines:
                    target.DrawLines(
                        (Pen)c.A!,
                        ((Point[])c.C!).AsSpan());
                    break;

                case DrawCommandKind.DrawText:
                    target.DrawText(
                        (FormattedText)c.A!,
                        new Point(c.V0, c.V1));
                    break;

                case DrawCommandKind.DrawGeometry:
                    target.DrawGeometry(
                        (Brush?)c.A,
                        (Pen?)c.B,
                        (Geometry)c.C!, (EdgeMode)(int)c.V0);
                    break;

                case DrawCommandKind.DrawImage:
                    target.DrawImage(
                        (ImageSource)c.A!,
                        new Rect(c.V0, c.V1, c.V2, c.V3),
                        (BitmapScalingMode)(int)c.V4);
                    break;

                case DrawCommandKind.DrawBackdropEffect:
                    target.DrawBackdropEffect(
                        new Rect(c.V0, c.V1, c.V2, c.V3),
                        (IBackdropEffect)c.A!,
                        new CornerRadius(c.V4, c.V5, c.V6, c.V7));
                    break;

                case DrawCommandKind.PushTransform:
                    target.PushTransform((Transform)c.A!);
                    break;

                case DrawCommandKind.PushClip:
                    target.PushClip((Geometry)c.A!);
                    break;

                case DrawCommandKind.PushRectangleClip:
                    target.PushRectangleClip(c.RectangleClipBounds);
                    break;

                case DrawCommandKind.PushOpacity:
                    target.PushOpacity(c.V0);
                    break;

                case DrawCommandKind.Pop:
                    target.Pop();
                    break;

                case DrawCommandKind.PushEffect:
                    target.PushEffect(
                        (IEffect)c.A!,
                        new Rect(c.V0, c.V1, c.V2, c.V3));
                    break;

                case DrawCommandKind.PopEffect:
                    target.PopEffect();
                    break;

                case DrawCommandKind.DrawLiquidGlass:
                    target.DrawLiquidGlass((LiquidGlassParameters)c.A!);
                    break;

                case DrawCommandKind.SetOffset:
                    // Whole-frame replay: drive the target's absolute Offset so the
                    // raw-local coords of the following draws land where the live
                    // render's per-child Offset put them.
                    if (target is IOffsetDrawingContext offsetSink)
                    {
                        offsetSink.Offset = new Point(c.V0, c.V1);
                    }
                    break;

                case DrawCommandKind.BeginEffectCapture:
                    var effectTarget = target as IEffectDrawingContext;
                    effectTarget?.BeginEffectCapture((float)c.V0, (float)c.V1, (float)c.V2, (float)c.V3);
                    (captureScopes ??= new()).Push((DrawCommandKind.BeginEffectCapture, effectTarget));
                    break;

                case DrawCommandKind.EndEffectCapture:
                    EndCapture(DrawCommandKind.BeginEffectCapture);
                    break;

                case DrawCommandKind.BeginBlendCapture:
                    var blendTarget=target is IBlendDrawingContext{SupportsBlendModes:true} blendSupported?blendSupported:null;
                    if(blendTarget is null)CssDiagnostics.Report("mix-blend-mode",CssDiagnosticReason.LossyConversion,null,"Replay target does not support isolated blending groups");
                    else blendTarget.BeginBlendCapture(new(c.V0,c.V1,c.V2,c.V3));
                    (captureScopes??=new()).Push((DrawCommandKind.BeginBlendCapture,blendTarget));break;
                case DrawCommandKind.EndBlendCapture:
                    completedBlend=EndCapture(DrawCommandKind.BeginBlendCapture) as IBlendDrawingContext;break;
                case DrawCommandKind.CompositeBlendCapture:
                    completedBlend?.CompositeBlendCapture((CssBlendMode)(int)c.V4,new(c.V0,c.V1,c.V2,c.V3));completedBlend=null;break;

                case DrawCommandKind.BeginAlphaMaskCapture:
                    var maskTarget = target is IAlphaMaskDrawingContext { SupportsAlphaMasks: true } supported ? supported : null;
                    if (maskTarget is null)
                        CssDiagnostics.Report("mask-image", CssDiagnosticReason.LossyConversion, null, "Replay target does not support grouped alpha masks");
                    else maskTarget.BeginAlphaMaskCapture(new(c.V0, c.V1, c.V2, c.V3));
                    (captureScopes ??= new()).Push((DrawCommandKind.BeginAlphaMaskCapture,maskTarget));
                    break;

                case DrawCommandKind.EndAlphaMaskCapture:
                    completedMask = EndCapture(DrawCommandKind.BeginAlphaMaskCapture) as IAlphaMaskDrawingContext;
                    break;

                case DrawCommandKind.ApplyAlphaMask:
                    if (completedMask is not null)
                    {
                        var mask = (DrawCommand.AlphaMaskData)c.A!;
                        completedMask.ApplyAlphaMask(mask.Coverage, mask.Width, mask.Height,
                            new(c.V0, c.V1, c.V2, c.V3), new(c.V4, c.V5, c.V6, c.V7));
                    }
                    completedMask = null;
                    break;

                case DrawCommandKind.ApplyElementEffect:
                    if (target is IEffectDrawingContext applyEffectSink)
                    {
                        var corners = (double[])c.C!;
                        applyEffectSink.ApplyElementEffectEllipticalWithBorder(
                            (IEffect)c.A!,
                            (float)c.V0, (float)c.V1, (float)c.V2, (float)c.V3,
                            (float)c.V4, (float)c.V5,
                            (float)corners[0], (float)corners[1],
                            (float)corners[2], (float)corners[3],
                            (float)corners[4], (float)corners[5],
                            (float)corners[6], (float)corners[7],
                            new Thickness(corners[8], corners[9], corners[10], corners[11]));
                    }
                    break;

                case DrawCommandKind.SetShapeType:
                    // Re-apply the SuperEllipse shape-type state in draw order so
                    // the following rounded-rect fill replays as a squircle (and
                    // in-order, not via the out-of-order geometry/Impeller path).
                    target.SetShapeType((int)c.V0, (float)c.V1);
                    break;

                case DrawCommandKind.ApplyCssTextShadowsOnly:
                    if (target is IEffectDrawingContext textShadowSink)
                        textShadowSink.ApplyCssTextShadowsOnly((IEffect)c.A!,
                            (float)c.V0, (float)c.V1, (float)c.V2, (float)c.V3,
                            (float)c.V4, (float)c.V5);
                    break;

                case DrawCommandKind.PaintCssShadowLayers:
                    if (target is IEffectDrawingContext shadowSink)
                    {
                        var corners = (double[])c.C!;
                        shadowSink.PaintCssShadowLayers((IEffect)c.A!, c.V4 > 0.5,
                            (float)c.V0, (float)c.V1, (float)c.V2, (float)c.V3,
                            (float)corners[0], (float)corners[1],
                            (float)corners[2], (float)corners[3],
                            (float)corners[4], (float)corners[5],
                            (float)corners[6], (float)corners[7],
                            new Thickness(corners[8], corners[9], corners[10], corners[11]));
                    }
                    break;

                case DrawCommandKind.DrawRecordedDrawing:
                    // Whole-frame scene graph: current Offset / clip / opacity /
                    // transform state was emitted immediately before this node.
                    // The nested drawing is immutable and can be replayed directly
                    // without rebuilding or copying its command list on the UI thread.
                    ReplayCore((RecordedDrawing)c.A!, target);
                    break;

            }
        }
        }
        finally
        {
            Exception? cleanup = null;
            while(captureScopes?.Count>0)
            {
                try{EndCapture(captureScopes.Peek().Kind);}
                catch(Exception error){cleanup??=error;}
            }
            if (cleanup is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanup).Throw();
        }
    }

}
