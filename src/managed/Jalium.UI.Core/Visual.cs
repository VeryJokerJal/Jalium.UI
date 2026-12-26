using System.Collections.Concurrent;
using Jalium.UI.Media;
using Jalium.UI.Media.Effects;
using Jalium.UI.Media.Media3D;
using Jalium.UI.Rendering;

namespace Jalium.UI.Media;

/// <summary>
/// Represents a node in the visual tree.
/// This is the base class for all renderable objects.
/// </summary>
public abstract class Visual : DependencyObject
{
    private Visual? _parent;
    internal ulong InputParentRevision { get; private set; }
    private readonly List<Visual> _children = new();
    private bool _isRenderDirty;
    private bool _isSubtreeDirty;
#pragma warning disable CS0618 // WPF parity requires retaining the legacy BitmapEffect surface.
    private BitmapEffect? _visualBitmapEffect;
    private BitmapEffectInput? _visualBitmapEffectInput;
#pragma warning restore CS0618
    private BitmapScalingMode _visualBitmapScalingMode;
    private CacheMode? _visualCacheMode;
    private Geometry? _visualClip;
    private EdgeMode _visualEdgeMode;
    private Effect? _visualEffect;
    private Vector _visualOffset;
    private double _visualOpacity = 1.0;
    private Brush? _visualOpacityMask;
    private Rect? _visualScrollableAreaClip;
    private TextHintingMode _visualTextHintingMode;
    private TextRenderingMode _visualTextRenderingMode;
    private Transform? _visualTransform;
    private DoubleCollection? _visualXSnappingGuidelines;
    private DoubleCollection? _visualYSnappingGuidelines;
    private DpiScale _dpiScale = new(1.0, 1.0);

    // Composition-only dirtiness, propagated UP the ancestor chain SEPARATELY from
    // the content flag _isSubtreeDirty. Set by MarkSubtreeDirtyForComposition (an
    // Opacity / RenderTransform / RenderTransformOrigin change) which deliberately
    // does NOT touch content. The distinction lets the damage-driven walk tell
    // "a descendant changed only how it composites (re-composite a cached layer)"
    // from "a descendant changed its CONTENT (must re-record / re-realize)". A
    // subtree is layer-eligible (Phase 4 GPU retained layer) precisely when it is
    // content-clean (!_isRenderDirty && !_isSubtreeDirty) even if composition-dirty.
    private bool _isSubtreeCompositionDirty;

    // Retained-mode drawing cache. When RenderCacheHost is installed, the
    // render loop records OnRender output into an opaque Drawing handle on
    // the first dirty frame and replays it from this slot on subsequent
    // clean frames. SetRenderDirty() implicitly invalidates the cache because
    // RenderDirect re-records whenever _isRenderDirty is true. Kept as object
    // so Core doesn't leak the Media.Rendering.RecordedDrawing concrete type.
    private object? _cachedDrawing;

    // Retained GPU layer handle (opaque native pointer; 0 = none). Holds this
    // visual's subtree CONTENT rasterized once into a persistent offscreen
    // texture for the damage-driven composited-animation fast path: while the
    // subtree is content-clean and animating Opacity/RenderTransform, the parent
    // composites this layer as a transformed quad instead of re-walking the
    // subtree (see RenderChildVisualInline / TryCompositeChildLayer).
    private nint _cachedLayer;
    private ConcurrentQueue<nint>? _layerReleases;
    private bool _mayContainTargetLayers;
    private Point _layerRasterPhase;
    private DpiScale _layerRasterScale;
    private Point _layerRasterOrientation;

    // True when the layer's baked content can no longer be trusted (this visual
    // or a descendant changed CONTENT) and must be re-realized before compositing.
    private bool _layerContentDirty = true;

    // Phase 1 damage-driven compositor: when true this visual is a "layer boundary"
    // — its subtree rasterizes once into a cached GPU layer (_cachedLayer) and the
    // parent composites that texture as a quad instead of re-emitting the subtree,
    // even when the subtree is STATIC (unlike the animation-only fast path above).
    // A descendant CONTENT change re-realizes ONLY this boundary's layer and stops
    // propagating subtree-dirty above it (see MarkSubtreeDirtyUp), so a sibling
    // boundary composites its unchanged texture instead of re-rasterizing every
    // frame — collapsing a hover from "re-raster all siblings" to "re-raster one".
    // Set via the Compositor.IsLayerRoot attached property. Opt-in only, non-nested.
    internal bool _isCompositorBoundary;

    /// <summary>
    /// Phase 1 damage-driven compositor opt-in: marks this visual as a layer
    /// boundary so its (possibly static) subtree caches into a GPU layer and
    /// siblings re-composite instead of re-rasterizing on an unrelated change.
    /// Set by controls (e.g. NavigationViewItem) opting a content-stable container
    /// in. MUST be non-nested (no boundary ancestor) — a nested boundary loses the
    /// win and can stale-composite an outer texture. See MarkSubtreeDirtyUp /
    /// TryCompositeChildLayer.
    /// </summary>
    protected internal bool IsLayerBoundary
    {
        get => _isCompositorBoundary;
        set => _isCompositorBoundary = value;
    }

    /// <summary>Gets or sets the resolved ClearType hint for this visual subtree.</summary>
    protected internal ClearTypeHint VisualClearTypeHint { get; set; } = ClearTypeHint.Auto;

#pragma warning disable CS0618 // The obsolete public members intentionally expose WPF's legacy types.
    /// <summary>Gets or sets the legacy bitmap effect associated with this visual.</summary>
    [Obsolete("BitmapEffect is deprecated. Use Effect instead.")]
    protected internal BitmapEffect? VisualBitmapEffect
    {
        get => _visualBitmapEffect;
        protected set => SetVisualState(ref _visualBitmapEffect, value);
    }

    /// <summary>Gets or sets the input used by the legacy bitmap-effect pipeline.</summary>
    [Obsolete("BitmapEffectInput is deprecated. Use Effect instead.")]
    protected internal BitmapEffectInput? VisualBitmapEffectInput
    {
        get => _visualBitmapEffectInput;
        protected set => SetVisualState(ref _visualBitmapEffectInput, value);
    }
#pragma warning restore CS0618

    /// <summary>Gets or sets the bitmap scaling mode used by this visual.</summary>
    protected internal BitmapScalingMode VisualBitmapScalingMode
    {
        get => _visualBitmapScalingMode;
        protected set => SetVisualState(ref _visualBitmapScalingMode, value);
    }

    /// <summary>Gets or sets the cache mode used by this visual.</summary>
    protected internal CacheMode? VisualCacheMode
    {
        get => _visualCacheMode;
        protected set => SetVisualState(ref _visualCacheMode, value);
    }

    /// <summary>Gets or sets this visual's composition clip.</summary>
    protected internal Geometry? VisualClip
    {
        get => _visualClip;
        protected set => SetVisualState(ref _visualClip, value);
    }

    /// <summary>Gets or sets the edge-rendering mode used by this visual.</summary>
    protected internal EdgeMode VisualEdgeMode
    {
        get => _visualEdgeMode;
        protected set => SetVisualState(ref _visualEdgeMode, value);
    }

    /// <summary>Gets or sets the shader effect associated with this visual.</summary>
    protected internal Effect? VisualEffect
    {
        get => _visualEffect;
        protected set => SetVisualState(ref _visualEffect, value);
    }

    /// <summary>Gets or sets the composition offset of this visual.</summary>
    protected internal Vector VisualOffset
    {
        get => _visualOffset;
        protected set => SetVisualState(ref _visualOffset, value, compositionOnly: true);
    }

    /// <summary>Gets or sets the composition opacity of this visual.</summary>
    protected internal double VisualOpacity
    {
        get => _visualOpacity;
        protected set
        {
            if (!double.IsFinite(value) || value < 0.0 || value > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            SetVisualState(ref _visualOpacity, value, compositionOnly: true);
        }
    }

    /// <summary>Gets or sets the opacity mask associated with this visual.</summary>
    protected internal Brush? VisualOpacityMask
    {
        get => _visualOpacityMask;
        protected set => SetVisualState(ref _visualOpacityMask, value);
    }

    /// <summary>Gets or sets an optional scrollable-area clip.</summary>
    protected internal Rect? VisualScrollableAreaClip
    {
        get => _visualScrollableAreaClip;
        protected set => SetVisualState(ref _visualScrollableAreaClip, value);
    }

    /// <summary>Gets or sets the text hinting mode used by this visual.</summary>
    protected internal TextHintingMode VisualTextHintingMode
    {
        get => _visualTextHintingMode;
        set => SetVisualState(ref _visualTextHintingMode, value);
    }

    /// <summary>Gets or sets the text rendering mode used by this visual.</summary>
    protected internal TextRenderingMode VisualTextRenderingMode
    {
        get => _visualTextRenderingMode;
        set => SetVisualState(ref _visualTextRenderingMode, value);
    }

    /// <summary>Gets or sets this visual's composition transform.</summary>
    protected internal Transform? VisualTransform
    {
        get => _visualTransform;
        protected set => SetVisualState(ref _visualTransform, value, compositionOnly: true);
    }

    /// <summary>Gets or sets the vertical-edge snapping guidelines.</summary>
    protected internal DoubleCollection? VisualXSnappingGuidelines
    {
        get => _visualXSnappingGuidelines;
        protected set => SetVisualState(ref _visualXSnappingGuidelines, value);
    }

    /// <summary>Gets or sets the horizontal-edge snapping guidelines.</summary>
    protected internal DoubleCollection? VisualYSnappingGuidelines
    {
        get => _visualYSnappingGuidelines;
        protected set => SetVisualState(ref _visualYSnappingGuidelines, value);
    }

    // Backends without per-target layer ownership keep their existing drain.
    private static readonly ConcurrentQueue<nint> s_pendingLayerDestroy = new();

    internal static bool TryDequeuePendingLayerDestroy(ConcurrentQueue<nint>? targetQueue, out nint handle) =>
        (targetQueue ?? s_pendingLayerDestroy).TryDequeue(out handle);

    // Wall-clock tick (Environment.TickCount64) of the last time this visual
    // entered RenderDirect with Visibility.Visible. The idle-resource reclaimer
    // uses this together with VisualRenderedObserver to find visuals that have
    // been hidden / clipped out of the viewport / detached from a painted window
    // for long enough that their cached resources can be released.
    // 0 means "never rendered" (still being constructed, or never attached).
    private long _lastRenderedTickMs;

    /// <summary>
    /// Static hook raised at the entry of <see cref="RenderDirect"/> after the
    /// visibility check passes. Stays <see langword="null"/> in default builds
    /// (no overhead beyond a single field-load + null branch on the render hot
    /// path); the idle-resource reclaimer installs a handler when
    /// <c>app.UseIdleResourceReclamation()</c> is called so it can track which
    /// visuals are still being painted each frame.
    /// </summary>
    /// <remarks>
    /// Handlers run on the UI thread, synchronously, on the render hot path.
    /// They MUST be allocation-free and MUST NOT throw, mutate the visual tree,
    /// or call back into rendering.
    /// </remarks>
    internal static Action<Visual>? VisualRenderedObserver;

    /// <summary>
    /// Wall-clock tick (<see cref="Environment.TickCount64"/>) of the last time
    /// this visual rendered with <see cref="Visibility.Visible"/>. Returns 0 if
    /// the visual has never been rendered. Read by the idle-resource reclaimer
    /// to compute how long the visual has been idle.
    /// </summary>
    internal long LastRenderedTickMs => _lastRenderedTickMs;

    /// <summary>
    /// Set to <see langword="true"/> the first time the idle-resource reclaimer
    /// records this visual into its tracked set, so the per-frame
    /// <see cref="VisualRenderedObserver"/> callback can early-return on the
    /// next thousand-plus frames without re-touching the tracking table.
    /// Reset to <see langword="false"/> if the reclaimer is shut down (so a
    /// subsequent <c>UseIdleResourceReclamation</c> call would re-track).
    /// </summary>
    internal bool IsTrackedByIdleReclaimer;

    /// <summary>
    /// Marks this visual as the root of a <c>ControlTemplate</c> instance owned
    /// by its parent <see cref="Visual"/> (typically a <c>Control</c>). When
    /// <see langword="true"/>, <see cref="RenderDirect"/> skips this visual in
    /// the regular children-render loop because the owning control renders it
    /// explicitly through <see cref="RenderTemplatedBackground"/> BEFORE its
    /// own <see cref="OnRender"/>. The visual remains a real visual child for
    /// layout, hit-testing, and visual-tree walks — only the render pass
    /// re-orders so that a self-drawing control's <c>OnRender</c> output is
    /// not painted over by an opaque template background.
    /// </summary>
    internal bool IsTemplatedRoot { get; set; }

    internal bool HasRetainedDrawingResources => _cachedDrawing is not null || _cachedLayer != 0;

    /// <summary>
    /// Releases the retained-mode drawing cache slot, if any, and forces the
    /// next render pass to re-record from <see cref="OnRender"/>. Called by
    /// the idle-resource reclaimer when the visual has been idle long enough
    /// that holding its baked command list is no longer worth the memory.
    /// </summary>
    /// <remarks>
    /// Safe to call from the UI thread at any time outside the render pass.
    /// The cache will be re-populated on the next dirty frame; correctness of
    /// the rendered output is unaffected.
    /// </remarks>
    internal void EvictRetainedDrawingCache()
    {
        // Also release any retained GPU layer — its texture is much larger than
        // the command list and there is no render context here, so defer the
        // native destroy to the next frame via the pending-destroy queue.
        RetireLayer();

        if (_cachedDrawing == null) return;
        var previousDrawing = _cachedDrawing;
        _cachedDrawing = null;
        global::Jalium.UI.Rendering.DrawingLifetime.Release(previousDrawing);
        // Force RenderDirect's record-or-replay branch to re-record next time.
        _isRenderDirty = true;
    }

    /// <summary>
    /// Installs the process-wide retained-mode drawing cache. When non-null,
    /// every visual's <c>OnRender</c> is recorded into an immutable Drawing
    /// on its first dirty frame and replayed verbatim on subsequent clean
    /// frames. A null value preserves the legacy immediate-mode behaviour
    /// where <c>OnRender</c> is invoked each frame.
    /// </summary>
    /// <remarks>
    /// Typically set once at startup by
    /// <c>Jalium.UI.Media.Rendering.MediaRenderCacheHost.Bootstrap()</c>,
    /// which is invoked from <c>RenderTargetDrawingContext</c>'s type
    /// initializer. Users can opt out via the
    /// <c>JALIUM_DISABLE_RENDER_CACHE=1</c> environment variable checked by
    /// that bootstrap.
    /// </remarks>
    internal static IRenderCacheHost? RenderCacheHost { get; set; }

    // Retained-mode cache telemetry — cumulative since process start.
    // DevTools subtracts last-frame snapshot to expose per-frame deltas via
    // RenderDiagnostics.RetainedCacheFrameStats. record = had to re-run
    // OnRender (dirty / first time); replay = served from _cachedDrawing
    // (the win); bypass = OnRender ran without caching at all (no host /
    // opted out / non-cacheable DC). When `record` dominates, the visual
    // tree is being marked dirty every frame — the win is in finding the
    // invalidation source, not in the cache itself.
    private static long s_retainedCacheRecords;
    private static long s_retainedCacheReplays;
    private static long s_retainedCacheBypasses;
    public static long RetainedCacheRecordsTotal  => System.Threading.Volatile.Read(ref s_retainedCacheRecords);
    public static long RetainedCacheReplaysTotal  => System.Threading.Volatile.Read(ref s_retainedCacheReplays);
    public static long RetainedCacheBypassesTotal => System.Threading.Volatile.Read(ref s_retainedCacheBypasses);

    /// <summary>
    /// Whether this Visual participates in the retained-mode drawing cache.
    /// </summary>
    /// <remarks>
    /// Default is <c>true</c> — <c>OnRender</c> is recorded on first dirty
    /// frame and replayed on subsequent clean frames.
    /// <para/>
    /// Override to <c>false</c> when <c>OnRender</c> is a pure delegator to
    /// external state (e.g. <c>TextBoxContentHost</c> whose <c>OnRender</c>
    /// forwards to its owner's <c>RenderTextContent</c>). Such visuals own
    /// no local rendering state, so <c>_isRenderDirty</c> cannot correctly
    /// track dirtiness: the owner's state can change without this visual's
    /// own cache ever being invalidated, and the cache would replay stale
    /// commands forever. Opting out forces immediate-mode per frame, which
    /// is correct for pure proxies.
    /// </remarks>
    protected virtual bool ParticipatesInRenderCache => true;
    // When true, this visual + all descendants are hidden from Diagnostics
    // (Layout / Binding / RoutedEvent recording). Set once for DevTools roots;
    // inherited by children through AddVisualChild so we don't need to walk
    // the VisualParent chain on every notification — a critical perf win and
    // also avoids false-negatives when the parent chain is momentarily broken
    // (e.g. VSP recycling, mid-attach Measure calls).
    //
    // Field initializer reads the thread-local creation scope so a Visual
    // constructed inside DiagnosticsScope.BeginIgnoredCreation() is flagged
    // immediately — this closes the constructor-time invalidation hole
    // (DP defaults / Header / Foreground sets fire InvalidateMeasure before
    // AddVisualChild ever runs).
    private bool _isDiagnosticsIgnored = Diagnostics.DiagnosticsScope.IsInIgnoredCreationScope;
    private byte _backdropReplayKinds;
    private int _backdropReplayCandidates;
    private int _autoContentVisibilityCount;

    internal bool HasAutoContentVisibilityInSubtree => _autoContentVisibilityCount != 0;

    // Maintain the count through physical visual ownership, including for subtrees
    // that are configured before being attached or are moved between scroll viewers.
    internal void AdjustAutoContentVisibilityCount(int delta)
    {
        for (Visual? current = this; current != null; current = current._parent)
            current._autoContentVisibilityCount += delta;
    }

    internal const byte BackdropReplayEffect = 1, BackdropReplayGlass = 2, BackdropReplayBlend = 4;
    internal bool HasBackdropReplayCandidates => _backdropReplayCandidates != 0;

    // Track potential backdrop readers through physical ownership. Visibility,
    // opacity and mutable effect settings are evaluated live only on these
    // sparse paths; ordinary scrolling trees need no per-frame property walk.
    internal void SetBackdropReplayCandidate(byte kind, bool present)
    {
        byte previous = _backdropReplayKinds;
        _backdropReplayKinds = present ? (byte)(previous | kind) : (byte)(previous & ~kind);
        int delta = (_backdropReplayKinds == 0 ? 0 : 1) - (previous == 0 ? 0 : 1);
        if (delta != 0) AdjustBackdropReplayCandidates(delta);
    }

    private void AdjustBackdropReplayCandidates(int delta)
    {
        for (Visual? current = this; current != null; current = current._parent)
            current._backdropReplayCandidates += delta;
    }
    [ThreadStatic]
    private static HashSet<Visual>? _renderPath;
    [ThreadStatic]
    private static int _renderDepth;
    private const int MaxRenderDepth = 1024;

    /// <summary>
    /// Gets the parent visual.
    /// </summary>
    protected new DependencyObject? VisualParent => _parent;

    /// <summary>Strongly typed helper for derived Jalium visuals.</summary>
    protected Visual? ParentVisual => _parent;

    /// <summary>
    /// Gets the number of child visuals.
    /// </summary>
    protected new virtual int VisualChildrenCount => _children.Count;

    /// <summary>
    /// Gets a child visual by index.
    /// </summary>
    /// <param name="index">The index of the child.</param>
    /// <returns>The child visual.</returns>
    protected new virtual Visual? GetVisualChild(int index)
    {
        if (index < 0 || index >= _children.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return _children[index];
    }

    internal Visual? InternalVisualParent => _parent;

    // Container overrides expose native content only. CSS formatting children
    // share the real visual parent while retaining the native public contracts.
    internal bool HasCssGeneratedChildren;
    internal int NativeVisualChildrenCount => VisualChildrenCount;
    internal Visual? NativeGetVisualChild(int index) => GetVisualChild(index);

    // Retain access to the attached source tree when CSS supplies a different
    // formatting view. Snapshot before callbacks that can change the tree.
    internal Visual[] SnapshotAttachedVisualChildren() => _children.ToArray();
    internal IReadOnlyList<Visual> AttachedVisualChildren => _children;
    internal int InternalVisualChildrenCount => HasCssGeneratedChildren && this is FrameworkElement owner
        ? Styling.CssGeneratedContent.VisualCount(owner) : VisualChildrenCount;

    internal Visual? InternalGetVisualChild(int index) => HasCssGeneratedChildren && this is FrameworkElement owner
        ? Styling.CssGeneratedContent.VisualChild(owner, index) : GetVisualChild(index);

    /// <summary>
    /// Adds a child visual.
    /// </summary>
    /// <param name="child">The child to add.</param>
    protected void AddVisualChild(Visual child)
    {
        ArgumentNullException.ThrowIfNull(child);

        if (ReferenceEquals(child, this))
        {
            throw new InvalidOperationException($"Visual cannot be added as its own child. visual={GetType().Name}");
        }

        for (var ancestor = this; ancestor != null; ancestor = ancestor._parent)
        {
            if (ReferenceEquals(ancestor, child))
            {
                throw new InvalidOperationException(
                    $"Adding child would create a visual cycle. child={child.GetType().Name}, parent={GetType().Name}");
            }
        }

        if (ReferenceEquals(child._parent, this))
        {
            // Idempotent fast-path: re-adding the same child to the same parent
            // should be a no-op. Happens during own-container realization when
            // multiple pipelines (ItemsControl populate + VSP realize) converge
            // on the same container within one layout pass.
            if (!_children.Any(candidate => ReferenceEquals(candidate, child)))
            {
                _children.Add(child);
                if (child._backdropReplayCandidates != 0)
                    AdjustBackdropReplayCandidates(child._backdropReplayCandidates);
                if (child._autoContentVisibilityCount != 0)
                    AdjustAutoContentVisibilityCount(child._autoContentVisibilityCount);
                Styling.CssCompositingProperties.TreeChanged();
                ((DependencyObject)this).VisualChildrenCount = InternalVisualChildrenCount;
            }
            ((DependencyObject)child).VisualParent = this;
            return;
        }

        if (child._parent != null)
        {
            throw new InvalidOperationException($"Visual already has a parent. child={child.GetType().Name}, parent={child._parent.GetType().Name}, attempted new parent={this.GetType().Name}");
        }

        var oldParent = child._parent;
        child.InputParentRevision++;
        child._parent = this;
        ((DependencyObject)child).VisualParent = this;
        _children.Add(child);
        if (child._mayContainTargetLayers)
            MarkTargetLayers();
        if (child._backdropReplayCandidates != 0)
            AdjustBackdropReplayCandidates(child._backdropReplayCandidates);
        if (child._autoContentVisibilityCount != 0)
            AdjustAutoContentVisibilityCount(child._autoContentVisibilityCount);
        Styling.CssCompositingProperties.TreeChanged();
        ((DependencyObject)this).VisualChildrenCount = InternalVisualChildrenCount;

        // Propagate diagnostics-ignored flag down. Doing this at attach time
        // (not at ShouldIgnore query time) means the check is O(1) later,
        // and can't race with mid-attach Measure calls.
        if (_isDiagnosticsIgnored && !child._isDiagnosticsIgnored)
            child.MarkDiagnosticsIgnoredSubtree();

        OnVisualChildrenChanged(child, null);
        child.OnVisualParentChanged(oldParent);
        DragDrop.VisualTreeChangedOverride?.Invoke(child);
        Diagnostics.VisualDiagnostics.NotifyVisualChildChanged(
            this,
            child,
            _children.Count - 1,
            Diagnostics.VisualTreeChangeType.Add);
    }

    /// <summary>
    /// True when this visual (or a DevTools-style ancestor) has been marked
    /// with <see cref="MarkDiagnosticsIgnoredSubtree"/>. Diagnostics layers
    /// use this for an O(1) "is DevTools" check.
    /// </summary>
    public bool IsDiagnosticsIgnored => _isDiagnosticsIgnored;

    /// <summary>
    /// Flag this visual + all current descendants so that Diagnostics hooks
    /// skip them. New descendants added later inherit the flag via
    /// <see cref="AddVisualChild"/>.
    /// </summary>
    public void MarkDiagnosticsIgnoredSubtree()
    {
        if (_isDiagnosticsIgnored) return;
        _isDiagnosticsIgnored = true;
        for (int i = 0; i < _children.Count; i++)
            _children[i].MarkDiagnosticsIgnoredSubtree();
    }

    /// <summary>
    /// Detaches this visual from its current parent, if any.
    /// Used by Popup to move a child into the PopupRoot overlay tree.
    /// </summary>
    internal void DetachFromVisualParent()
    {
        if (_parent != null)
        {
            _parent.RemoveVisualChild(this);
        }
    }

    /// <summary>
    /// Removes a child visual.
    /// </summary>
    /// <param name="child">The child to remove.</param>
    protected void RemoveVisualChild(Visual child)
    {
        ArgumentNullException.ThrowIfNull(child);

        if (child._parent != this)
        {
            return;
        }

        var oldParent = child._parent;
        child.InputParentRevision++;
        child._parent = null;
        // A page may drop its last reference before the idle reclaimer sees
        // it. Retire its native layers before any removal callback can reparent it.
        if (child._mayContainTargetLayers)
            child.ReleaseDetachedTargetLayers();
        ((DependencyObject)child).VisualParent = null;
        for (int index = 0; index < _children.Count; index++)
        {
            if (!ReferenceEquals(_children[index], child))
                continue;

            _children.RemoveAt(index);
            if (child._backdropReplayCandidates != 0)
                AdjustBackdropReplayCandidates(-child._backdropReplayCandidates);
            if (child._autoContentVisibilityCount != 0)
                AdjustAutoContentVisibilityCount(-child._autoContentVisibilityCount);
            break;
        }
        Styling.CssCompositingProperties.TreeChanged();
        ((DependencyObject)this).VisualChildrenCount = InternalVisualChildrenCount;

        Automation.EventSinkRegistry.Sink?.OnVisualRemoved(child, this);
        OnVisualChildrenChanged(null, child);
        child.OnVisualParentChanged(oldParent);
        DragDrop.VisualTreeChangedOverride?.Invoke(child);
        Diagnostics.VisualDiagnostics.NotifyVisualChildChanged(
            this,
            child,
            -1,
            Diagnostics.VisualTreeChangeType.Remove);
    }

    /// <summary>
    /// Forces the cached <see cref="DependencyObject.VisualChildrenCount"/> shim to
    /// re-read the live <see cref="VisualChildrenCount"/> override. Subclasses whose
    /// override depends on state that flips WITHOUT an Add/RemoveVisualChild call
    /// (e.g. a transition flag) must call this after mutating that state so the cached
    /// bound stays consistent with <see cref="GetVisualChild"/>.
    /// </summary>
    protected void SyncVisualChildrenCount()
    {
        ((DependencyObject)this).VisualChildrenCount = InternalVisualChildrenCount;
    }

    /// <summary>
    /// Called when the visual parent changes.
    /// </summary>
    /// <param name="oldParent">The previous parent visual, or null.</param>
    protected virtual void OnVisualParentChanged(Visual? oldParent)
    {
        OnVisualParentChanged((DependencyObject?)oldParent);
    }

    /// <summary>Called when the dependency-object visual parent changes.</summary>
    protected internal virtual void OnVisualParentChanged(DependencyObject? oldParent)
    {
    }

    /// <summary>
    /// Internal method for VisualCollection to add a child.
    /// Calls AddVisualChild which is protected.
    /// </summary>
    internal void InternalAddVisualChild(Visual child) => AddVisualChild(child);

    /// <summary>
    /// Internal method for VisualCollection to remove a child.
    /// Calls RemoveVisualChild which is protected.
    /// </summary>
    internal void InternalRemoveVisualChild(Visual child) => RemoveVisualChild(child);

    /// <summary>
    /// Called when visual children change.
    /// </summary>
    /// <param name="visualAdded">The child that was added, if any.</param>
    /// <param name="visualRemoved">The child that was removed, if any.</param>
    protected virtual void OnVisualChildrenChanged(Visual? visualAdded, Visual? visualRemoved)
    {
        OnVisualChildrenChanged((DependencyObject?)visualAdded, visualRemoved);
    }

    /// <summary>Called when dependency-object children are added to or removed from this visual.</summary>
    protected internal virtual void OnVisualChildrenChanged(
        DependencyObject? visualAdded,
        DependencyObject? visualRemoved)
    {
    }

    private void SetVisualState<T>(ref T storage, T value, bool compositionOnly = false)
    {
        if (EqualityComparer<T>.Default.Equals(storage, value))
        {
            return;
        }

        storage = value;
        if (compositionOnly)
        {
            MarkSubtreeDirtyForComposition();
        }
        else
        {
            SetRenderDirty();
        }
    }

    /// <summary>
    /// Gets whether this element needs re-rendering.
    /// </summary>
    internal bool IsRenderDirty => _isRenderDirty;

    /// <summary>
    /// Gets whether this element or any descendant needs re-rendering (CONTENT
    /// dirtiness — set via <see cref="SetRenderDirty"/>). Composition-only changes
    /// (Opacity / RenderTransform) do NOT set this; see
    /// <see cref="IsSubtreeCompositionDirty"/>.
    /// </summary>
    internal bool IsSubtreeDirty => _isSubtreeDirty;

    /// <summary>
    /// Gets whether this element or any descendant has a pending composition-only
    /// change (Opacity / RenderTransform / RenderTransformOrigin) with no content
    /// change. Propagated by <see cref="MarkSubtreeDirtyForComposition"/>.
    /// </summary>
    internal bool IsSubtreeCompositionDirty => _isSubtreeCompositionDirty;

    /// <summary>
    /// Marks this element as needing re-rendering and propagates subtree dirty flag up.
    /// </summary>
    internal void SetRenderDirty()
    {
        _isRenderDirty = true;
        // Content changed → any cached GPU layer for this visual is stale and must
        // be re-realized (the texture is reused; only its pixels are re-rendered).
        _layerContentDirty = true;
        InvalidateAncestorTextClips();
        MarkSubtreeDirtyUp();
    }

    /// <summary>
    /// Propagates the subtree-dirty flag up without invalidating this visual's own
    /// cached drawing. Used by composition-only invalidations (Opacity, RenderTransform,
    /// RenderTransformOrigin animations) where the parent re-traverses the child loop
    /// every frame and reads the live property values via PushOpacity / PushTransform,
    /// so the child's recorded command list remains correct. Skipping the render-dirty
    /// flip avoids needlessly re-recording OnRender for the animated element.
    /// </summary>
    internal void MarkSubtreeDirtyForComposition()
    {
        InvalidateAncestorTextClips();
        MarkSubtreeCompositionDirtyUp();
    }

    private void InvalidateAncestorTextClips()
    {
        for (var ancestor = _parent; ancestor is not null; ancestor = ancestor._parent)
            if (ancestor is DependencyObject dependency && CssBackgroundPaintProperties.Get(dependency)?.UsesTextClip == true)
            {
                ancestor._isRenderDirty = true;
                ancestor._layerContentDirty = true;
            }
    }

    /// <summary>
    /// Propagates the CONTENT subtree dirty flag to all ancestors.
    /// </summary>
    private void MarkSubtreeDirtyUp()
    {
        var current = this;
        while (current != null)
        {
            // Damage-driven compositor boundary: a descendant CONTENT change makes
            // this boundary re-realize its own cached layer.
            if (current._isCompositorBoundary)
            {
                current._isRenderDirty = true;
            }
            // Propagate subtree-dirty ALL THE WAY UP — do NOT stop at the boundary.
            // TryCompositeChildLayer bakes an ELIGIBLE ancestor's whole subtree into a
            // single cached texture and composites it WITHOUT descending (its gate is
            // !_isRenderDirty && !_isSubtreeDirty). If a descendant change stopped at
            // the inner boundary, such an ancestor stays "content-clean" and composites
            // its STALE texture — the changed element (a hover Background highlight,
            // IsSelected, any content update) is never re-realized and never repaints
            // until a full invalidation, i.e. "only repaints when the mouse moves".
            // Marking _isSubtreeDirty up forces every caching ancestor to re-descend
            // and re-realize the dirty element. Sibling subtrees are unaffected — a
            // content-clean sibling still composites its own cached texture — and
            // non-caching ancestors already descend unconditionally, so this only ever
            // changes the behaviour of an ancestor that would otherwise composite stale.
            if (current._isSubtreeDirty)
            {
                break; // already propagated to the root by an earlier mark this frame
            }
            current._isSubtreeDirty = true;
            current = current._parent;
        }
    }

    /// <summary>
    /// Propagates the COMPOSITION-ONLY subtree dirty flag to all ancestors without
    /// touching the content flag, so a clean-content subtree under a composited
    /// animation stays layer-eligible (its cached GPU layer is re-composited at the
    /// new transform/opacity rather than re-recorded). Short-circuits once an
    /// ancestor is already marked, exactly like <see cref="MarkSubtreeDirtyUp"/>.
    ///
    /// <para>Every STRICT ancestor additionally gets <see cref="_layerContentDirty"/>:
    /// a retained layer bakes its whole subtree — including each descendant's
    /// Opacity / RenderTransform — into ONE texture and composites it applying only
    /// the LAYER OWNER's own live opacity/transform. A descendant's composition change
    /// therefore makes that texture stale, and the composite gate reads content flags
    /// only, so without this the owner keeps compositing the captured pixels and the
    /// descendant's animation freezes at the value it happened to be captured at.
    /// The observed failure: a list row (generated item containers are compositor
    /// boundaries) whose layer was realized on the one frame its fade-in sat at
    /// Opacity 0 stayed invisible for good — laid out, IsVisible, Opacity back at 1,
    /// simply never re-realized.</para>
    ///
    /// <para>This mark is deliberately NOT short-circuited on
    /// <see cref="_isSubtreeCompositionDirty"/>: an element inside a composited layer
    /// is never re-rendered, so its flags are never cleared, and the short-circuit
    /// would stop the walk at the animating element itself on every frame after the
    /// first — precisely the case that has to reach the caching ancestor.</para>
    /// </summary>
    private void MarkSubtreeCompositionDirtyUp()
    {
        var current = this;
        Visual? child = null;
        var propagateFlag = true;

        while (current != null)
        {
            // current is a strict ancestor of the element whose composition changed
            // once we have stepped up at least one level.
            if (child != null)
            {
                current._layerContentDirty = true;
            }

            if (propagateFlag)
            {
                if (current._isSubtreeCompositionDirty)
                {
                    propagateFlag = false;
                }
                else
                {
                    current._isSubtreeCompositionDirty = true;
                }
            }

            child = current;
            current = current._parent;
        }
    }

    /// <summary>
    /// Clears dirty flags after rendering.
    /// </summary>
    internal void ClearRenderDirty()
    {
        _isRenderDirty = false;
        _isSubtreeDirty = false;
        _isSubtreeCompositionDirty = false;
    }

    /// <summary>
    /// Performs hit testing at the specified point.
    /// </summary>
    /// <param name="point">The point to test.</param>
    /// <returns>The hit test result, or null if nothing was hit.</returns>
    protected virtual HitTestResult? HitTestCore(Point point)
    {
        return null;
    }

    protected virtual HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters)
    {
        ArgumentNullException.ThrowIfNull(hitTestParameters);
        return HitTestCore(hitTestParameters.HitPoint);
    }

    protected virtual GeometryHitTestResult? HitTestCore(GeometryHitTestParameters hitTestParameters)
    {
        ArgumentNullException.ThrowIfNull(hitTestParameters);
        return null;
    }

    internal HitTestResult? HitTestPointCore(PointHitTestParameters hitTestParameters) =>
        HitTestCore(hitTestParameters);

    internal GeometryHitTestResult? HitTestGeometryCore(GeometryHitTestParameters hitTestParameters) =>
        HitTestCore(hitTestParameters);

    internal virtual Rect ContentBoundsCore =>
        this is UIElement element ? new Rect(element.RenderSize) : Rect.Empty;

    /// <summary>
    /// Whether descendants may paint beyond this visual's layout bounds. Such a
    /// subtree cannot be rejected or captured into a texture using RenderSize alone.
    /// Its individual descendants still participate in ordinary viewport culling.
    /// </summary>
    internal virtual bool HasUnboundedContent => false;

    /// <summary>Controls that paint their backdrop in OnRender opt out of the shared paint step.</summary>
    internal virtual bool RendersBackdropEffectInOnRender => false;

    /// <summary>A template part owns the backdrop; the control must not also sample its own bounds.</summary>
    internal virtual bool RendersBackdropEffectInTemplate => false;

    /// <summary>A template part owns the element effect and its capture bounds.</summary>
    internal virtual bool RendersEffectInTemplate => false;

    /// <summary>Returns retained vector content for VisualTreeHelper.GetDrawing.</summary>
    internal virtual DrawingGroup? DrawingCore => null;

    /// <summary>
    /// Performs rendering using the specified drawing context.
    /// Renders this element and all visible children.
    /// </summary>
    /// <param name="drawingContext">The drawing context.</param>
    public void Render(DrawingContext drawingContext)
    {
        if (Styling.CssContainmentProperties.SuppressedBySkippedAncestor(this)) return;
        if (CssBackgroundTextClip.Active)
        {
            if (!CssBackgroundTextClip.IsRoot(this) && this is FrameworkElement { CssLayout.IsOutOfFlow: true }) return;
            if (CssBackgroundTextClip.TryEnterRoot(this))
            {
                _renderPath ??= new HashSet<Visual>();
                bool added = _renderPath.Add(this);
                try { RenderTextClipContent(drawingContext); }
                finally { if (added) _renderPath.Remove(this); }
                return;
            }
        }
        if (Jalium.UI.Controls.CssFirstLinePainter.Skip(this)) return;
        _renderPath ??= new HashSet<Visual>();

        if (_renderDepth > MaxRenderDepth)
        {
            return;
        }

        if (!_renderPath.Add(this))
        {
            return;
        }

        _renderDepth++;
        try
        {
            RenderDirect(drawingContext);
        }
        finally
        {
            _renderDepth--;
            _renderPath.Remove(this);
            if (_renderDepth == 0 && _renderPath.Count > 0)
            {
                _renderPath.Clear();
            }
        }
    }

    private void RenderTextClipContent(DrawingContext drawingContext)
    {
        var dirty = _isRenderDirty;
        var subtree = _isSubtreeDirty;
        var composition = _isSubtreeCompositionDirty;
        var renderedTick = _lastRenderedTickMs;
        try { RenderDirectCore(drawingContext); }
        finally
        {
            _isRenderDirty = dirty;
            _isSubtreeDirty = subtree;
            _isSubtreeCompositionDirty = composition;
            _lastRenderedTickMs = renderedTick;
        }
    }

    private void RenderDirect(DrawingContext drawingContext)
    {
        if (CssBackgroundTextClip.Active) { RenderTextClipContent(drawingContext); return; }
        using var blending = Jalium.UI.Controls.CssCompositingPainter.Begin(this, drawingContext);
        using var mask = Jalium.UI.Controls.CssMaskPainter.Begin(this, drawingContext);
        RenderDirectCore(drawingContext);
        mask?.Complete();
        blending?.Complete();
    }

    private void RenderDirectCore(DrawingContext drawingContext)
    {
        // Respect UIElement visibility at render entry.
        // Hidden and Collapsed should not render.
        if (this is UIElement thisElementVisibility &&
            (thisElementVisibility.Visibility != Visibility.Visible ||
             Styling.CssLineClampLayout.VisuallySuppressed(thisElementVisibility) ||
             Styling.CssDisplayProperties.IsCollapsedFlexItem(thisElementVisibility)))
        {
            _isRenderDirty = false;
            _isSubtreeDirty = false;
            _isSubtreeCompositionDirty = false;
            return;
        }
        if (!Styling.CssTransform3D.IsActivePlane(this) &&
            this is UIElement backfaceElement &&
            Styling.CssTransform3D.IsBackfaceCulled(backfaceElement))
        {
            _isRenderDirty = false;
            _isSubtreeDirty = false;
            _isSubtreeCompositionDirty = false;
            return;
        }
        if (!Styling.CssTransform3D.IsActivePlane(this) &&
            this is UIElement root3D &&
            Styling.CssTransform3D.IsEffectivePreserve3D(root3D))
        {
            Styling.CssTransform3D.RenderRoot3DContext(drawingContext, root3D);
            _isRenderDirty = false;
            _isSubtreeDirty = false;
            _isSubtreeCompositionDirty = false;
            return;
        }
        var suppressOwnPaint = this is UIElement cssVisibilityElement &&
            Styling.CssDisplayProperties.EffectiveVisibility(cssVisibilityElement) != Visibility.Visible;
        suppressOwnPaint |= Jalium.UI.Controls.CssFirstLinePainter.SuppressOwn(this);
        if (Styling.CssContentsLayout.IsContents(this))
        {
            RenderContentsChildren(drawingContext);
            _isRenderDirty = _isSubtreeDirty = _isSubtreeCompositionDirty = false;
            return;
        }
        if (Styling.CssContentsLayout.Suppressed(this)) return;

        // Stamp the "last rendered" tick so the idle-resource reclaimer can
        // tell how long this visual has been off-screen. Updated AFTER the
        // visibility gate so Hidden/Collapsed visuals correctly look idle, and
        // BEFORE we recurse into children so the parent counts as rendered the
        // moment its own subtree starts. Viewport-clipped children naturally
        // never reach this line because ShouldRenderChild short-circuits the
        // child.Render() call entirely.
        _lastRenderedTickMs = Environment.TickCount64;
        var renderedObserver = VisualRenderedObserver;
        if (!CssBackgroundTextClip.Active && renderedObserver != null)
        {
            renderedObserver(this);
        }

        // Check for an element effect (BlurEffect, DropShadowEffect, etc.).
        // Most effects capture the whole subtree. Pure CSS box shadows on
        // background-only hosts finish the capture before rendering children.
        IEffect? activeEffect = null;
        IEffect? combinedCssShadows = null;
        bool isCssFilterCapture = false;
        IEffectDrawingContext? effectDc = null;
        float captureX = 0, captureY = 0, captureW = 0, captureH = 0;
        bool effectCaptureOpen = false;
        bool pushedClip = false;
        bool pushedChildClip = false;
        bool pushedCssClip = false;
        Geometry? cssClipGeometry = null;
        var hasTableDecorationBox = this is FrameworkElement tableDecorationOwner &&
            Styling.CssTableLayout.DecorationBox(tableDecorationOwner) is not null;
        var compositeShadowBeforeChildren = CanCompositeCssBoxShadowBeforeChildren && !hasTableDecorationBox;

        if (!RendersEffectInTemplate && this is UIElement effectElement &&
            effectElement.Effect is IEffect eff &&
            eff.HasEffect &&
            !(suppressOwnPaint && eff is Media.Effects.Effect { CssBoxShadowLayer: true } &&
              eff is not Media.Effects.EffectGroup { CssCombinedShadowAndFilter: true }) &&
            drawingContext is IEffectDrawingContext edc &&
            edc.IsElementEffectCaptureEnabled &&
            drawingContext is IOffsetDrawingContext offsetDc)
        {
            if (eff is Media.Effects.Effect { CssBoxShadowLayer: true } &&
                eff is not Media.Effects.EffectGroup { CssCombinedShadowAndFilter: true } &&
                edc.SupportsCssShadowLayers)
            {
                // CSS box shadows use the box contour, not captured content alpha.
                // Native layer providers can paint them directly; avoid allocating
                // and compositing a full offscreen surface for every styled input.
                combinedCssShadows = eff;
            }
            else if (eff is Media.Effects.EffectGroup { CssCombinedShadowAndFilter: true } combined &&
                combined.Children.Count == 2 && (suppressOwnPaint ||
                    edc.SupportsCssShadowLayers && compositeShadowBeforeChildren))
            {
                if (!suppressOwnPaint) combinedCssShadows = combined.Children[0];
                activeEffect = combined.Children[1];
            }
            else
            {
                activeEffect = eff;
            }
            isCssFilterCapture = activeEffect is Media.Effects.Effect { CssFilterLayer: true } ||
                eff is Media.Effects.EffectGroup { CssCombinedShadowAndFilter: true };
            effectDc = edc;

            var padding = eff.EffectPadding;
            if (isCssFilterCapture && effectElement is FrameworkElement outlineElement &&
                outlineElement.OutlineBrush is not null &&
                (outlineElement.OutlineStyle == OutlineStyle.Auto ||
                 outlineElement.OutlineThickness > 0) &&
                outlineElement.OutlineStyle != OutlineStyle.None)
            {
                var reach = Math.Max(0.0,
                    outlineElement.OutlineOffset +
                    (outlineElement.OutlineStyle == OutlineStyle.Auto ? 3 : outlineElement.OutlineThickness));
                padding = new Thickness(padding.Left + reach, padding.Top + reach,
                    padding.Right + reach, padding.Bottom + reach);
            }
            var size = effectElement.RenderSize;
            var left = offsetDc.Offset.X - padding.Left;
            var top = offsetDc.Offset.Y - padding.Top;
            var right = offsetDc.Offset.X + size.Width + padding.Right;
            var bottom = offsetDc.Offset.Y + size.Height + padding.Bottom;

            // Pixel-snap the offscreen capture bounds to avoid sub-pixel resampling jitter
            // when effect parameters (e.g. Blur radius / Shadow depth) change continuously.
            var snappedLeft = Math.Floor(left);
            var snappedTop = Math.Floor(top);
            var snappedRight = Math.Ceiling(right);
            var snappedBottom = Math.Ceiling(bottom);
            captureX = (float)snappedLeft;
            captureY = (float)snappedTop;
            captureW = (float)Math.Max(0.0, snappedRight - snappedLeft);
            captureH = (float)Math.Max(0.0, snappedBottom - snappedTop);

            if (activeEffect != null)
            {
                effectDc.BeginEffectCapture(captureX, captureY, captureW, captureH);
                effectCaptureOpen = true;
            }
        }

        try
        {
            // clip-path encloses the entire painted box, including its border and outline.
            // Keep it outside the temporary layout/overflow clip, which Border removes
            // before drawing its outer stroke.
            if (this is UIElement clipPathElement && drawingContext is IClipDrawingContext cssClipContext &&
                Styling.CssClipPathProperties.GetGeometry(clipPathElement) is { } cssClip)
            {
                cssClipContext.PushClip(cssClip);
                pushedCssClip = true;
                cssClipGeometry = cssClip;
            }
            PaintCombinedCssShadowLayer(inset: false);
            // A backdrop belongs beneath the element's own background, template,
            // and children. Paint it at the border-box edge before overflow clips
            // are pushed; Border and ScrollBar use their own backdrop placement.
            if (!suppressOwnPaint && !hasTableDecorationBox && !RendersBackdropEffectInOnRender && !RendersBackdropEffectInTemplate &&
                this is UIElement backdropElement &&
                backdropElement.BackdropEffect is { HasEffect: true } backdrop &&
                backdropElement.RenderSize is { Width: > 0, Height: > 0 } backdropSize)
            {
                var backdropRect = new Rect(backdropSize);
                var radius = Styling.CssBorderRadiusProperties.Get(backdropElement);
                var explicitClip = backdropElement.Clip;
                var clipDepth = 0;
                try
                {
                    if (radius is not null)
                    {
                        drawingContext.PushClip(new Styling.CssRoundedRectangleGeometry(
                            backdropRect, radius.Resolve(backdropSize)));
                        clipDepth++;
                    }
                    if (explicitClip is not null)
                    {
                        drawingContext.PushClip(explicitClip);
                        clipDepth++;
                    }
                    drawingContext.DrawBackdropEffect(backdropRect, backdrop,
                        radius is null ? GetCornerRadius(backdropElement) : new CornerRadius(0));
                }
                finally
                {
                    for (var i = 0; i < clipDepth; i++) drawingContext.Pop();
                }
            }
            // Push clip BEFORE OnRender so the element's own drawing is also clipped
            // (matches WPF semantics: ClipToBounds clips the element itself + children).
            Geometry? clipGeometry = null;
            if (this is UIElement thisElement)
            {
                clipGeometry = thisElement.GetLayoutClip();
            }
            clipGeometry = Styling.CssTableLayout.WrapperClip(this, clipGeometry);

            var deferLayoutClip = this is UIElement { LayoutClipIncludesSelf: false };
            if (!deferLayoutClip && clipGeometry != null && drawingContext is IClipDrawingContext clipContext)
            {
                clipContext.PushClip(clipGeometry);
                pushedClip = true;
            }

        // Templated-background layer. Painted BEFORE OnRender so that a
        // self-drawing control (e.g. ChartBase, custom visualisations) whose
        // ControlTemplate has an opaque Background is not obscured by its
        // own template root. The template root is rendered explicitly here
        // and skipped in the regular children loop below (gated on
        // child.IsTemplatedRoot). For visuals without a templated root this
        // is a no-op virtual call. The live drawing context is used directly
        // — the template's own cacheable visuals recurse through Render()
        // and pick up the retained-mode cache themselves.
        Jalium.UI.Controls.CssBorderImagePainter.PrepareTemplate(this);
        var suppressTableFrame = Styling.CssTableLayout.SuppressFrame(this);
        if (!suppressTableFrame) RenderTemplatedBackground(drawingContext);

        // Retained-mode cache path. When a render cache host is installed
        // AND the live drawing context opts in via ICacheableDrawingContext,
        // OnRender is captured into an immutable command list the first time
        // the visual becomes dirty and replayed on subsequent clean frames.
        // The cached handle survives across frames; SetRenderDirty simply
        // flips _isRenderDirty, and RenderDirect re-records when it notices.
        //
        // The marker gate exists because OnRender accepts any DrawingContext
        // subclass — user code (typically tests) may pattern-match the
        // argument for context-specific probing. Substituting a recorder for
        // such a context would break the match. Only contexts that advertise
        // themselves as cache-safe participate in caching.
        //
        // Invariants preserved against the legacy path:
        //  - OnRender still sees a DrawingContext that honours IOffsetDrawingContext
        //    and IClipBoundsDrawingContext for ambient-state reads.
        //  - Commands arrive at drawingContext in the same order and with the
        //    same arguments as the legacy direct-dispatch path.
        //  - Any push (transform / clip / opacity / effect) recorded during
        //    OnRender has its matching pop recorded too, so drawingContext's
        //    state stacks remain balanced post-replay.
        var cacheHost = RenderCacheHost;
        var useRenderCache = !CssBackgroundTextClip.Active && !suppressOwnPaint && !Jalium.UI.Controls.CssFirstLinePainter.Active && !Jalium.UI.Controls.CssInlineSelectionPainter.Active && cacheHost != null &&
            ParticipatesInRenderCache && drawingContext is ICacheableDrawingContext;
        // A direct render can show the new content without replacing a retained
        // drawing from an earlier frame. Keep its dirty bit until a cacheable
        // context actually records the replacement.
        var retainedCacheNeedsRefresh = _isRenderDirty && _cachedDrawing != null &&
            !useRenderCache;
        if (useRenderCache)
        {
            if (_isRenderDirty || _cachedDrawing == null)
            {
                var recorder = cacheHost.CreateRecorder(drawingContext);
                bool recorded = false;
                object? replacement = null;
                try
                {
                    if (!Jalium.UI.Controls.CssColumnBoxPainter.PaintOwn(this, recorder) && !Styling.CssTableLayout.PaintOwn(this, recorder))
                    {
                        Jalium.UI.Controls.CssBorderImagePainter.EmptyBackground(this, recorder);
                        if (!Styling.CssReplacedContent.Background(this, recorder)) OnRender(recorder);
                    }
                    Styling.CssTableLayout.PaintColumns(this, recorder);
                    Jalium.UI.Controls.CssColumnBoxPainter.PaintRules(this, recorder);
                    recorded = true;
                }
                finally
                {
                    replacement = cacheHost.FinishRecord(recorder);
                    if (!recorded) global::Jalium.UI.Rendering.DrawingLifetime.Release(replacement);
                }
                var previousDrawing = _cachedDrawing;
                _cachedDrawing = replacement;
                global::Jalium.UI.Rendering.DrawingLifetime.Release(previousDrawing);
                System.Threading.Interlocked.Increment(ref s_retainedCacheRecords);
            }
            else
            {
                System.Threading.Interlocked.Increment(ref s_retainedCacheReplays);
            }
            cacheHost.Replay(_cachedDrawing!, drawingContext);
        }
        else if (!suppressOwnPaint)
        {
            if (!Jalium.UI.Controls.CssColumnBoxPainter.PaintOwn(this, drawingContext) && !Styling.CssTableLayout.PaintOwn(this, drawingContext))
            {
                Jalium.UI.Controls.CssBorderImagePainter.EmptyBackground(this, drawingContext);
                if (!Styling.CssReplacedContent.Background(this, drawingContext)) OnRender(drawingContext);
            }
            Styling.CssTableLayout.PaintColumns(this, drawingContext);
            Jalium.UI.Controls.CssColumnBoxPainter.PaintRules(this, drawingContext);
            System.Threading.Interlocked.Increment(ref s_retainedCacheBypasses);
        }

        if ((activeEffect is Media.Effects.Effect { CssBoxShadowLayer: true } &&
             compositeShadowBeforeChildren) ||
            (combinedCssShadows != null && compositeShadowBeforeChildren))
        {
            // A CSS box shadow is part of the box decoration. Finish the
            // background capture now, leaving descendants and the later border
            // stroke above the inset shadow. Its outer part must not inherit
            // this element's temporary layout clip.
            if (pushedClip && drawingContext is IClipDrawingContext shadowClipContext)
            {
                pushedClip = false;
                shadowClipContext.Pop();
            }
            if (combinedCssShadows != null)
                PaintCombinedCssShadowLayer(inset: true);
            else
                CompleteEffectCapture();
            if (!deferLayoutClip && clipGeometry != null &&
                drawingContext is IClipDrawingContext restoredClipContext)
            {
                restoredClipContext.PushClip(clipGeometry);
                pushedClip = true;
            }
        }

        if (deferLayoutClip && clipGeometry != null && drawingContext is IClipDrawingContext childClipContext)
        {
            childClipContext.PushClip(clipGeometry);
            pushedClip = true;
        }

        var childClipGeometry = this is UIElement childClipElement
            ? childClipElement.GetChildLayoutClip()
            : null;
        childClipGeometry = Styling.CssTableLayout.WrapperClip(this, childClipGeometry);
        if (childClipGeometry != null && drawingContext is IClipDrawingContext insetClipContext)
        {
            insetClipContext.PushClip(childClipGeometry);
            pushedChildClip = true;
        }

        var tableBorderPainted = RenderVisualChildren(drawingContext, suppressOwnPaint);

        // Pop child clip BEFORE OnPostRender so OnPostRender executes outside the
        // layout clip. This matters for Border: its stroke is rendered in
        // OnPostRender on the *outer* rounded-rect (centred on the stroke ring),
        // but the layout clip from GetLayoutClip uses the *inner* rounded-rect
        // shape (matching the element's visible Background, so that child
        // content is clipped to the visible area instead of bleeding past the
        // stroke). If the stroke draw ran inside that inner clip, the outer
        // half of the stroke pen would be sliced off and the stroke would visibly
        // shrink. OnPostRender after the pop sidesteps that — children still
        // get the inner clip; the stroke renders unconstrained on the outer
        // shape; the result is a clean visible boundary where nothing leaks
        // past the stroke into the BorderThickness ring.
        if (pushedChildClip && drawingContext is IClipDrawingContext insetClipContext2)
        {
            pushedChildClip = false;
            insetClipContext2.Pop();
        }
        if (pushedClip && drawingContext is IClipDrawingContext clipContext2)
        {
            pushedClip = false;
            clipContext2.Pop();
        }

        if (!suppressOwnPaint && !tableBorderPainted && !Jalium.UI.Controls.CssColumnBoxPainter.PaintBorder(this, drawingContext) && !Styling.CssTableLayout.PaintGridBorder(this, drawingContext) && !Styling.CssTableLayout.SuppressBorder(this) && !Styling.CssReplacedContent.Border(this, drawingContext)) OnPostRender(drawingContext);
        if (!suppressOwnPaint) Styling.CssTableLayout.PaintFlowBorders(this, drawingContext);
        if (!suppressOwnPaint) Styling.CssLineClampLayout.PaintMarkers(this, drawingContext);

        // Self-drawing/templated controls historically composite their inset
        // shadow after their painted group. Preserve that order without a capture.
        if (combinedCssShadows != null && !compositeShadowBeforeChildren)
            PaintCombinedCssShadowLayer(inset: true);

        // CSS filters consume the completed painted group, including its
        // outline. Native XAML effects keep the established sharp outline
        // after their composite.
        if (isCssFilterCapture && !suppressOwnPaint)
            RenderOutlineCore(drawingContext);

        CompleteEffectCapture();

        void PaintCombinedCssShadowLayer(bool inset)
        {
            if (combinedCssShadows == null || effectDc == null)
                return;
            var offset = (drawingContext as IOffsetDrawingContext)?.Offset ??
                new Point(captureX, captureY);
            var size = (this as UIElement)?.RenderSize ??
                new Size(captureW, captureH);
            var tableGridBox = this is FrameworkElement shadowTableElement
                ? Styling.CssTableLayout.DecorationBox(shadowTableElement) : null;
            if (tableGridBox is { } gridBox)
            {
                offset = new Point(offset.X + gridBox.X, offset.Y + gridBox.Y);
                size = gridBox.Size;
            }
            var cssRadius = this is UIElement cssElement
                ? Styling.CssBorderRadiusProperties.Get(cssElement)?.Resolve(size)
                : null;
            var nativeRadius = this is UIElement nativeElement
                ? GetCornerRadius(nativeElement) : default;
            var borderProperty = this is UIElement borderElement
                ? Styling.CssDependencyPropertyLookup.Find(borderElement.GetType(), "BorderThickness")
                : null;
            var border = tableGridBox is { } borderGridBox && this is FrameworkElement borderTableOwner
                ? Styling.CssBoxMetrics.BackgroundInsets(borderTableOwner, borderTableOwner.CssLayout?.ContainingWidthCache ?? borderGridBox.Width).Border
                : borderProperty is not null &&
                  this is UIElement borderOwner &&
                  borderOwner.GetValue(borderProperty) is Thickness thickness
                ? thickness : default;
            if (this is FrameworkElement { IsCssColumnFrame: true, CssColumnBox: { } columnBox } columnOwner &&
                columnBox.InlineFragments is null && columnBox.Pieces.Length > 0)
            {
                var clone = Styling.CssBoxDecorationBreakProperties.Value(columnOwner) == Styling.CssBoxDecorationBreak.Clone;
                foreach (var piece in columnBox.Pieces)
                {
                    var dest = piece.Destination;
                    var hasTop = clone || piece.Source.Top <= 0.0001;
                    var hasBottom = clone || piece.Source.Bottom >= columnBox.NaturalSize.Height - 0.0001;
                    var pieceRadius = Styling.CssBorderRadiusProperties.Get(columnOwner)?.Resolve(clone ? dest.Size : columnBox.NaturalSize);
                    var pieceBorder = new Thickness(border.Left, hasTop ? border.Top : 0, border.Right, hasBottom ? border.Bottom : 0);
                    effectDc.PaintCssShadowLayers(combinedCssShadows, inset,
                        (float)(offset.X + dest.X), (float)(offset.Y + dest.Y), (float)dest.Width, (float)dest.Height,
                        hasTop ? (float)(pieceRadius?.TopLeft.Width ?? nativeRadius.TopLeft) : 0f,
                        hasTop ? (float)(pieceRadius?.TopLeft.Height ?? nativeRadius.TopLeft) : 0f,
                        hasTop ? (float)(pieceRadius?.TopRight.Width ?? nativeRadius.TopRight) : 0f,
                        hasTop ? (float)(pieceRadius?.TopRight.Height ?? nativeRadius.TopRight) : 0f,
                        hasBottom ? (float)(pieceRadius?.BottomRight.Width ?? nativeRadius.BottomRight) : 0f,
                        hasBottom ? (float)(pieceRadius?.BottomRight.Height ?? nativeRadius.BottomRight) : 0f,
                        hasBottom ? (float)(pieceRadius?.BottomLeft.Width ?? nativeRadius.BottomLeft) : 0f,
                        hasBottom ? (float)(pieceRadius?.BottomLeft.Height ?? nativeRadius.BottomLeft) : 0f, pieceBorder);
                }
                return;
            }
            effectDc.PaintCssShadowLayers(combinedCssShadows, inset,
                (float)offset.X, (float)offset.Y, (float)size.Width, (float)size.Height,
                (float)(cssRadius?.TopLeft.Width ?? nativeRadius.TopLeft),
                (float)(cssRadius?.TopLeft.Height ?? nativeRadius.TopLeft),
                (float)(cssRadius?.TopRight.Width ?? nativeRadius.TopRight),
                (float)(cssRadius?.TopRight.Height ?? nativeRadius.TopRight),
                (float)(cssRadius?.BottomRight.Width ?? nativeRadius.BottomRight),
                (float)(cssRadius?.BottomRight.Height ?? nativeRadius.BottomRight),
                (float)(cssRadius?.BottomLeft.Width ?? nativeRadius.BottomLeft),
                (float)(cssRadius?.BottomLeft.Height ?? nativeRadius.BottomLeft), border);
        }

        void CompleteEffectCapture()
        {
            if (activeEffect == null || effectDc == null)
                return;
            // Offscreen captures have their own clip stack. Balance the CSS clip
            // inside that stack before restoring the parent target, then push it
            // again so the effect output is clipped on the parent surface too.
            if (pushedCssClip && drawingContext is IClipDrawingContext capturedClipContext)
            {
                pushedCssClip = false;
                capturedClipContext.Pop();
            }
            effectCaptureOpen = false;
            effectDc.EndEffectCapture();
            if (cssClipGeometry != null && drawingContext is IClipDrawingContext effectClipContext)
            {
                effectClipContext.PushClip(cssClipGeometry);
                pushedCssClip = true;
            }
            if (isCssFilterCapture)
            {
                // SourceGraphic includes the full painted apron from shadows
                // and outlines, not just the element's RenderSize.
                effectDc.ApplyElementEffect(activeEffect,
                    captureX, captureY, captureW, captureH,
                    captureX, captureY, 0, 0, 0, 0);
                activeEffect = null;
                effectDc = null;
                return;
            }
            var elemOffset = (drawingContext is IOffsetDrawingContext odc2) ? odc2.Offset : new Point(captureX, captureY);
            var elemSize = (this is UIElement ue) ? ue.RenderSize : new Size(captureW, captureH);
            var tableGridBox = this is FrameworkElement effectTableElement
                ? Styling.CssTableLayout.DecorationBox(effectTableElement) : null;
            if (tableGridBox is { } gridBox)
            {
                elemOffset = new Point(elemOffset.X + gridBox.X, elemOffset.Y + gridBox.Y);
                elemSize = gridBox.Size;
            }

            // CSS keeps two used radii per corner outside the public circular CornerRadius.
            // Preserve that contour through retained recording and the optional native effect
            // extension; native/current/animated radius takeover makes Get return null and keeps
            // the established scalar path.
            if (this is UIElement cornerElement &&
                Styling.CssBorderRadiusProperties.Get(cornerElement) is { } cssRadius)
            {
                var used = cssRadius.Resolve(elemSize);
                var borderProperty = Styling.CssDependencyPropertyLookup.Find(
                    cornerElement.GetType(), "BorderThickness");
                var border = tableGridBox is { } borderGridBox && cornerElement is FrameworkElement borderTableOwner
                    ? Styling.CssBoxMetrics.BackgroundInsets(borderTableOwner, borderTableOwner.CssLayout?.ContainingWidthCache ?? borderGridBox.Width).Border
                    : borderProperty is not null &&
                      cornerElement.GetValue(borderProperty) is Thickness thickness
                    ? thickness : default;
                effectDc.ApplyElementEffectEllipticalWithBorder(activeEffect,
                    (float)elemOffset.X, (float)elemOffset.Y,
                    (float)elemSize.Width, (float)elemSize.Height,
                    captureX, captureY,
                    (float)used.TopLeft.Width, (float)used.TopLeft.Height,
                    (float)used.TopRight.Width, (float)used.TopRight.Height,
                    (float)used.BottomRight.Width, (float)used.BottomRight.Height,
                    (float)used.BottomLeft.Width, (float)used.BottomLeft.Height,
                    border);
            }
            else
            {
                var cr = (this is UIElement nativeCornerElement)
                    ? GetCornerRadius(nativeCornerElement)
                    : new CornerRadius(0);
                // A CSS inset shadow still uses the padding edge when a native local/bound
                // CornerRadius wins over CSS. Pass that authoritative circular radius through
                // the same contour channel; a native-only Effect keeps its established path.
                var cssEffect = this is UIElement styledElement &&
                    styledElement.GetEffectiveValueLayer(UIElement.EffectProperty) is
                        DependencyValueStore.Layer.CssBase or DependencyValueStore.Layer.CssState;
                var hasInset = activeEffect.EffectTypeId is
                    (int)Media.Effects.EffectType.InnerShadow or
                    (int)Media.Effects.EffectType.EffectGroup;
                if (cssEffect && hasInset && this is UIElement insetElement)
                {
                    var borderProperty = Styling.CssDependencyPropertyLookup.Find(
                        insetElement.GetType(), "BorderThickness");
                    var border = tableGridBox is { } borderGridBox && insetElement is FrameworkElement borderTableOwner
                        ? Styling.CssBoxMetrics.BackgroundInsets(borderTableOwner, borderTableOwner.CssLayout?.ContainingWidthCache ?? borderGridBox.Width).Border
                        : borderProperty is not null &&
                          insetElement.GetValue(borderProperty) is Thickness thickness
                        ? thickness : default;
                    effectDc.ApplyElementEffectEllipticalWithBorder(activeEffect,
                        (float)elemOffset.X, (float)elemOffset.Y,
                        (float)elemSize.Width, (float)elemSize.Height,
                        captureX, captureY,
                        (float)cr.TopLeft, (float)cr.TopLeft,
                        (float)cr.TopRight, (float)cr.TopRight,
                        (float)cr.BottomRight, (float)cr.BottomRight,
                        (float)cr.BottomLeft, (float)cr.BottomLeft,
                        border);
                }
                else
                {
                    effectDc.ApplyElementEffect(activeEffect,
                        (float)elemOffset.X, (float)elemOffset.Y,
                        (float)elemSize.Width, (float)elemSize.Height,
                        captureX, captureY,
                        (float)cr.TopLeft, (float)cr.TopRight,
                        (float)cr.BottomRight, (float)cr.BottomLeft);
                }
            }
            activeEffect = null;
            effectDc = null;
        }

        if (!isCssFilterCapture && !suppressOwnPaint)
            RenderOutlineCore(drawingContext);

        if (pushedCssClip && drawingContext is IClipDrawingContext finalCssClipContext)
        {
            pushedCssClip = false;
            finalCssClipContext.Pop();
        }

        // Clearing this visual's own dirty flags here is correct for the
        // damage-driven gate (Phase 4). The child loop above is UNCONDITIONAL
        // with respect to dirty state: every non-template-root child is handed
        // to RenderChildVisualInline — content-dirty / subtree-dirty does NOT
        // gate the walk (there is no IsSubtreeDirty-gated skip anywhere in it).
        // RenderChildVisualInline skips a child only for the reasons below,
        // none of which loses pending work when this visual resets its OWN
        // aggregate flags:
        //   - Visibility != Visible: an invisible child legitimately renders
        //     nothing this frame.
        //   - clip-bounds culling (ShouldRenderChild): the child's bounds miss
        //     the context's CurrentClipBounds (viewport / damage region). This
        //     is ORTHOGONAL to dirty state — a content-dirty child can be
        //     culled — but a culled child is never walked, so its OWN flags are
        //     left intact and its pending work rides on the child itself, not
        //     on this visual's aggregate flags that we clear here.
        //   - the retained-layer composite fast path (TryCompositeChildLayer),
        //     which is taken only for a content-clean child (its
        //     !_isRenderDirty && !_isSubtreeDirty gate) — so a composited child
        //     genuinely has nothing pending either.
        // _isSubtreeDirty is consumed only by that composite gate, and any
        // later content change re-runs SetRenderDirty -> MarkSubtreeDirtyUp,
        // re-propagating it (and _layerContentDirty) back up through this
        // visual; so resetting the baseline here cannot strand future work. A
        // composition-dirty child is likewise re-marked every frame the
        // animation actually moves (Part A gates invalidation on real value
        // change), so clearing the composition flag here cannot strand a
        // pending composite.
        _isRenderDirty = retainedCacheNeedsRefresh;
        _isSubtreeDirty = false;
        _isSubtreeCompositionDirty = false;
        if (!CssBackgroundTextClip.Active && this is FrameworkElement contentsHost) Styling.CssContentsLayout.CompletePaint(contentsHost);
        }
        finally
        {
            // User rendering code is allowed to throw. Never leave the shared
            // drawing context's clip or native offscreen target open: a window can
            // catch the exception and continue the same process/frame, in which
            // case leaked state would clip or redirect every following visual.
            try
            {
                if (pushedChildClip && drawingContext is IClipDrawingContext insetClipContext)
                {
                    pushedChildClip = false;
                    insetClipContext.Pop();
                }
                if (pushedClip && drawingContext is IClipDrawingContext clipContext)
                {
                    pushedClip = false;
                    clipContext.Pop();
                }
                if (pushedCssClip && drawingContext is IClipDrawingContext cssClipContext)
                {
                    pushedCssClip = false;
                    cssClipContext.Pop();
                }
            }
            finally
            {
                // Ending the native capture is more important than preserving a
                // clip cleanup exception: it restores the actual render target.
                if (effectCaptureOpen && effectDc != null)
                {
                    effectCaptureOpen = false;
                    effectDc.EndEffectCapture();
                }
            }
        }
    }

    /// <summary>
    /// Extracts the CornerRadius from an element by looking for the CLR property.
    /// Returns zero radii if the element doesn't have one.
    /// </summary>
    internal static CornerRadius GetCornerRadius(UIElement element)
    {
        // AOT-safe DependencyProperty lookup via the registry (no reflection).
        var dp = DependencyProperty.FromName(element.GetType(), "CornerRadius");
        if (dp != null && element.GetValue(dp) is CornerRadius cr)
            return cr;
        return new CornerRadius(0);
    }

    private static bool ShouldRenderChild(DrawingContext drawingContext, UIElement child, Point childOffset,
        out bool? needs3DRendering)
    {
        needs3DRendering = null;
        if (drawingContext is not IClipBoundsDrawingContext { CurrentClipBounds: Rect clipBounds })
        {
            return true;
        }

        if (clipBounds.Width <= 0 || clipBounds.Height <= 0)
            return false;

        // Canvas layout bounds describe its arrange slot, not the extent of its
        // absolutely positioned children. Panning that slot offscreen must not
        // discard children that have been brought into view by the same transform.
        if (child.HasUnboundedContent)
            return true;

        // CurrentClipBounds is expressed in the drawing context's CURRENT managed
        // coordinate space. RenderTargetDrawingContext keeps clips in surface space
        // internally, but maps them back through the inverse native transform while a
        // Viewbox/RenderTransform is active. Therefore the child bounds compared here
        // must use childOffset plus only the CHILD'S transform. GetRenderBounds() is in
        // final surface space and includes every ancestor transform; comparing it with
        // the inverse-mapped clip culls visible descendants in the lower/right part of
        // an upscaled Viewbox.
        // Extra ink (outline ring, LiquidGlass shadow) must widen the culling bounds the
        // same way GetDirtyRenderBounds widens the dirty rect — otherwise an element whose
        // body is outside the clip but whose ring reaches into it gets culled wholesale.
        Rect localBounds;
        double extraInk = child.GetExtraDirtyPadding();
        if (child.Effect is IEffect effect && effect.HasEffect)
        {
            var padding = effect.EffectPadding;
            var size = child.RenderSize;
            localBounds = new Rect(
                -padding.Left - extraInk,
                -padding.Top - extraInk,
                size.Width + padding.Left + padding.Right + extraInk * 2,
                size.Height + padding.Top + padding.Bottom + extraInk * 2);
        }
        else if (extraInk > 0)
        {
            var size = child.RenderSize;
            localBounds = new Rect(
                -extraInk, -extraInk, size.Width + extraInk * 2, size.Height + extraInk * 2);
        }
        else
        {
            var size = child.RenderSize;
            localBounds = new Rect(0, 0, size.Width, size.Height);
        }

        var project3D = Styling.CssTransform3D.Needs3DRendering(child);
        needs3DRendering = project3D;
        Rect childBounds = MapChildBoundsToCurrentDrawingSpace(child, childOffset, localBounds, project3D);

        return clipBounds.IntersectsWith(childBounds);
    }

    /// <summary>
    /// Maps a child's local ink bounds into the managed coordinate space currently
    /// exposed by the drawing context. Ancestor transforms are already accounted for
    /// by <see cref="IClipBoundsDrawingContext.CurrentClipBounds"/>; applying them here
    /// again would mix current-drawing and final-surface coordinates.
    /// </summary>
    private static Rect MapChildBoundsToCurrentDrawingSpace(
        UIElement child,
        Point childOffset,
        Rect localBounds,
        bool project3D)
    {
        if (project3D)
        {
            var m3d = Styling.CssTransform3D.GetElementMatrix3DInParent(child, includeRenderOffset: true);
            var vb = child.VisualBounds;
            var ro = child.RenderOffset;
            var baseX = childOffset.X - vb.X - ro.X;
            var baseY = childOffset.Y - vb.Y - ro.Y;
            var proj = Styling.CssTransform3D.TransformLocalRectBounds(m3d, localBounds);
            if (!proj.IsEmpty)
                return new Rect(proj.X + baseX, proj.Y + baseY, proj.Width, proj.Height);
        }

        var transform = child.EffectiveRenderTransform;
        if (transform == null)
        {
            return new Rect(
                childOffset.X + localBounds.X,
                childOffset.Y + localBounds.Y,
                localBounds.Width,
                localBounds.Height);
        }

        var size = child.RenderSize;
        var origin = child.RenderTransformOrigin;
        double originX = origin.X * size.Width;
        double originY = origin.Y * size.Height;
        var matrix = transform.Value;

        Point MapPoint(double x, double y)
        {
            double localX = x - originX;
            double localY = y - originY;
            return new Point(
                localX * matrix.M11 + localY * matrix.M21 + matrix.OffsetX
                    + originX + childOffset.X,
                localX * matrix.M12 + localY * matrix.M22 + matrix.OffsetY
                    + originY + childOffset.Y);
        }

        double left = localBounds.X;
        double top = localBounds.Y;
        double right = localBounds.X + localBounds.Width;
        double bottom = localBounds.Y + localBounds.Height;
        var p0 = MapPoint(left, top);
        var p1 = MapPoint(right, top);
        var p2 = MapPoint(left, bottom);
        var p3 = MapPoint(right, bottom);

        double minX = Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X));
        double minY = Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y));
        double maxX = Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X));
        double maxY = Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y));
        return new Rect(minX, minY, maxX - minX, maxY - minY);
    }

    /// <summary>
    /// Override to render content after children (useful for overlays like scrollbars).
    /// </summary>
    /// <param name="drawingContext">The drawing context.</param>
    protected virtual void OnPostRender(DrawingContext drawingContext)
    {
    }

    /// <summary>
    /// True when OnRender paints the box background while descendants and the
    /// border are painted later, allowing CSS box shadows to be composited at
    /// that boundary. Other visuals keep their whole-subtree effect capture.
    /// </summary>
    protected virtual bool CanCompositeCssBoxShadowBeforeChildren => false;

    /// <summary>
    /// Renders the element's outline after OnPostRender and outside its layout
    /// clip. CSS filters capture it before applying the filter; native XAML
    /// effects retain their sharp outline afterward. The hook is separate from
    /// OnPostRender because some controls do not call its base implementation.
    /// </summary>
    internal virtual void RenderOutlineCore(DrawingContext drawingContext)
    {
    }

    /// <summary>
    /// Returns true if <paramref name="transform"/> carries rotation or skew (off-
    /// diagonal terms). The first-cut layer composite (via the bitmap quad path)
    /// bakes only scale+translate, so rotated/skewed subtrees fall back.
    /// </summary>
    private static bool TransformHasRotationOrSkew(Transform transform)
    {
        var m = transform.Value;
        return Math.Abs(m.M12) > 1e-6 || Math.Abs(m.M21) > 1e-6;
    }

    /// <summary>
    /// Returns true when compositing a retained layer would resample its source
    /// texels, i.e. the live transform carries any scale other than 1.
    ///
    /// <para><b>Upscaling</b> was always excluded: retained layers are realized at the
    /// element's untransformed <see cref="UIElement.RenderSize"/>, and enlarging that
    /// texture turns vector paths and text into a blurry bitmap.</para>
    ///
    /// <para><b>Downscaling is now excluded too</b>, because the composite places it wrong.
    /// <c>CompositeLayer</c> hands native an <b>absolute</b> <c>worldBounds</c> rectangle and
    /// leaves a non-translate transform on the native matrix stack (only the pure-translate
    /// case folds its delta into the rectangle — see RetainedLayerTranslateCompositeTests).
    /// The scale then ends up composed about the wrong fixed point, so the cached texture is
    /// blitted at an offset of <c>(1-scale) * F</c> from where the element's ink is accounted
    /// for. Measured in the XAML designer, whose preview surface is a
    /// <c>ScaleTransform</c> nested inside a pan <c>TranslateTransform</c>: correct at 100%,
    /// shifted down-right at 50%, shifted up-left at 200% — exactly that signature, while
    /// layout (ActualWidth/Height and arrange offsets) stayed correct throughout.
    /// A <c>DropShadowEffect</c> anywhere in the subtree used to hide it by making the
    /// subtree ineligible for a layer (see SubtreeHasEffect), which is why it surfaced only
    /// when that effect was removed.</para>
    ///
    /// <para>Translate-only (and opacity-only) compositing is unaffected and keeps the fast
    /// path — that is the case the composite math is actually pinned for. Restoring scaled
    /// compositing requires fixing the fixed-point composition in
    /// <c>RenderTargetDrawingContext.CompositeLayer</c> first; until then a scaled subtree
    /// renders inline, which costs caching but is correct.</para>
    /// </summary>
    internal static bool TransformWouldRescaleRetainedLayer(Transform? transform)
    {
        if (transform == null)
            return false;

        var m = transform.Value;
        var scaleX = Math.Sqrt(m.M11 * m.M11 + m.M12 * m.M12);
        var scaleY = Math.Sqrt(m.M21 * m.M21 + m.M22 * m.M22);
        const double epsilon = 1e-6;
        return Math.Abs(scaleX - 1.0) > epsilon || Math.Abs(scaleY - 1.0) > epsilon;
    }

    private bool RetireLayer()
    {
        if (_cachedLayer == 0) return false;
        (_layerReleases ?? s_pendingLayerDestroy).Enqueue(_cachedLayer);
        _cachedLayer = 0;
        _layerReleases = null;
        _layerContentDirty = true;
        return true;
    }

    private void MarkTargetLayers()
    {
        // Conservative until detach. Virtualized lists need not walk subtrees
        // that never acquired a native layer.
        for (Visual? v = this; v != null && !v._mayContainTargetLayers; v = v._parent)
            v._mayContainTargetLayers = true;
    }

    private void ReleaseDetachedTargetLayers()
    {
        _mayContainTargetLayers = false;
        if (_layerReleases != null)
            ReleaseLayerIfAny(this);
        // Use the actual attachments. The public collection may already be
        // changing, and its virtual accessors can run application code.
        foreach (var child in _children)
            if (child._mayContainTargetLayers)
                child.ReleaseDetachedTargetLayers();
    }

    /// <summary>Queues this visual's retained layer (if any) for fence-gated
    /// destruction and marks it for re-realization.</summary>
    private static void ReleaseLayerIfAny(Visual v)
    {
        if (v.RetireLayer())
        {
            // The just-released layer was being composited at this element's screen slot
            // (typically WITH a live sub-1 opacity / transform while an animation ran).
            // Now the element drops back to inline rendering — e.g. an Opacity fade that
            // animated 0→1 loses layer eligibility (hasComposite == false) at exactly 1.0.
            // Only flagging _layerContentDirty is not enough: the element's own recorded
            // drawing is NOT re-recorded (that gate keys off _isRenderDirty) and, crucially,
            // no ancestor is told to re-descend, so a caching ancestor keeps compositing the
            // released layer's STALE mid-animation (translucent) result — the element never
            // settles to its final appearance until a mouse-driven full repaint. This is the
            // generic "opacity-fade popup stays half-transparent" animation bug. SetRenderDirty
            // flips _isRenderDirty + _layerContentDirty AND propagates subtree-dirty to the
            // root so every caching ancestor re-realizes this element at its final opacity.
            v.SetRenderDirty();
        }
    }

    /// <summary>
    /// Releases the retained GPU layers of <paramref name="root"/>'s entire
    /// subtree into the pending-destroy queue. Called by the window's
    /// device-lost recovery BEFORE the failed render target is disposed: layer
    /// textures live on the failed device, so every cached handle must be
    /// destroyed through the OLD target (whose native graveyard is still
    /// alive) and re-realized from scratch on the new device. Leaving them
    /// cached would composite stale-device textures into the new device's
    /// first frame — the same driver AV the recovery is escaping from.
    /// </summary>
    internal static void ReleaseRetainedLayersRecursive(Visual root)
    {
        ReleaseLayerIfAny(root);
        int count = root.InternalVisualChildrenCount;
        for (int i = 0; i < count; i++)
        {
            if (root.InternalGetVisualChild(i) is Visual child)
                ReleaseRetainedLayersRecursive(child);
        }
    }

    internal static void InvalidateRetainedLayersRecursive(Visual root)
    {
        if (root._cachedLayer != 0)
            root._layerContentDirty = true;

        int count = root.InternalVisualChildrenCount;
        for (int i = 0; i < count; i++)
        {
            if (root.InternalGetVisualChild(i) is Visual child)
                InvalidateRetainedLayersRecursive(child);
        }
    }

    /// <summary>
    /// Attempts the retained-GPU-layer fast path for <paramref name="child"/>:
    /// realize its content-clean subtree into a persistent texture once, then
    /// composite that texture with the live opacity/transform instead of
    /// re-walking + re-emitting the subtree. Returns true if the child was
    /// composited via a layer (caller must NOT render it normally); false to fall
    /// back to the regular push+recurse path.
    /// </summary>
    private bool TryCompositeChildLayer(DrawingContext drawingContext, UIElement child,
        Point childOffset, Transform? transform, double opacity)
    {
        if (child._isCompositorBoundary) Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.LAYER_SEEN);
        if (drawingContext is not ILayerCompositingDrawingContext layerCtx || !layerCtx.SupportsRetainedLayers)
            return false;
        if (drawingContext is not IOffsetDrawingContext offsetContext)
            return false;

        // Effects use the offscreen-capture machinery the layer path also uses.
        // A latency-sensitive drawing context can explicitly suppress element
        // effects (live resize); in that mode the subtree is rendered directly
        // into the retained layer and no nested effect capture exists to conflict.
        bool elementEffectsEnabled =
            drawingContext is not IEffectDrawingContext effectContext ||
            effectContext.IsElementEffectCaptureEnabled;
        // Extra ink (outline ring) paints outside RenderSize, but the retained layer
        // texture is sized exactly (childOffset, RenderSize) — capturing would clip it.
        if (!child.ParticipatesInRenderCache || child.HasUnboundedContent || Styling.CssCompositingProperties.ContainsBlend(child) ||
            Styling.CssTransform3D.Needs3DRendering(child) ||
            (elementEffectsEnabled && child.Effect is IEffect ce && ce.HasEffect) ||
            child.GetExtraDirtyPadding() > 0)
        {
            if (child._isCompositorBoundary) Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.CB_NOCACHE);
            ReleaseLayerIfAny(child);
            return false;
        }

        // CONTENT dirty (this visual or any descendant) → must re-record this
        // frame; keep the layer but mark it for re-realization once clean.
        if (child._isRenderDirty || child._isSubtreeDirty)
        {
            if (child._isCompositorBoundary) Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.LAYER_DIRTY);
            child._layerContentDirty = true;
            return false;
        }

        // Worth a layer when EITHER (a) there is a composited animation to apply
        // cheaply (a live transform or sub-1 opacity — the original fast path), OR
        // (b) this is an opted-in damage-driven compositor boundary
        // (Compositor.IsLayerRoot), even a STATIC one, so a content-clean sibling
        // composites its cached texture instead of re-rasterizing every hover frame.
        // Adding (b) is strictly additive — (a) behaves exactly as before. Rotation/
        // skew, ANY scale != 1, and trivial/leaf subtrees are excluded: the composite only
        // places a pure translate (or opacity) correctly, see TransformWouldRescaleRetainedLayer.
        bool hasComposite = transform != null || opacity < 1.0;
        bool rotation = transform != null && TransformHasRotationOrSkew(transform);
        bool rescalesLayer = TransformWouldRescaleRetainedLayer(transform);
        var size = child.RenderSize;
        bool eligible = (child._isCompositorBoundary || hasComposite) && !rotation && !rescalesLayer
            && size.Width >= 1.0 && size.Height >= 1.0
            && child.InternalVisualChildrenCount > 0;

        if (!eligible)
        {
            if (child._isCompositorBoundary) Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.LAYER_INELIG);
            ReleaseLayerIfAny(child);
            return false;
        }

        // 子树（任意后代）含 effect → 必须退出 retained 模式。:786 已对 child 自身的 Effect
        // 做了同样的排除，但漏了后代：retained-layer capture 会渲染整个子树，子树里 effect
        // 元素的 BeginEffectCapture→BeginOffscreenCapture 会因 inRetainedCapture_=true 被
        // guard 拒绝（offscreen capture 不能嵌套 retained capture，EndOffscreenCapture 会把
        // RT 恢复成 swap-chain 而非 layer），导致 glow/阴影/backdrop 等 effect 静默消失。
        // resize 把带动画的容器翻上 layer 路径正是触发点（独显才有 retained-layer 优化）。
        if ((elementEffectsEnabled && SubtreeHasEffectOrExtraInk(child)) || SubtreeHasNonTranslateTransform(child))
        {
            if (child._isCompositorBoundary) Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.CB_EFFECT);
            ReleaseLayerIfAny(child);
            return false;
        }

        // A border's antialiased outer edge can cover pixels just outside its
        // layout rectangle. Preserve that apron when a clean subtree switches
        // from direct painting to a retained layer on a composition-only frame.
        var worldBounds = new Rect(childOffset.X - 1, childOffset.Y - 1, size.Width + 2, size.Height + 2);

        // Capture at the same translated pixel phase as direct painting. A
        // logical integer translation can be fractional at the target DPI.
        // Reuse remains cheap for integer physical movement; a different phase
        // must rasterize again rather than filtering already-antialiased text.
        var translation = transform?.Value ?? Matrix.Identity;
        var origin = child.RenderTransformOrigin;
        double originX = origin.X * size.Width, originY = origin.Y * size.Height;
        var captureOffset = new Point(childOffset.X + translation.OffsetX + originX * (1 - translation.M11),
            childOffset.Y + translation.OffsetY + originY * (1 - translation.M22));
        var orientation = new Point(translation.M11, translation.M22);
        var rasterScale = layerCtx.RetainedLayerRasterScale;
        static double PixelPhase(double value, double scale)
        {
            double physical = (float)value * (float)scale;
            return physical - Math.Floor(physical);
        }
        var phase = new Point(PixelPhase(captureOffset.X, rasterScale.DpiScaleX),
            PixelPhase(captureOffset.Y, rasterScale.DpiScaleY));
        static bool SamePhase(double a, double b)
        {
            double delta = Math.Abs(a - b);
            return delta < 0.0001 || Math.Abs(delta - 1) < 0.0001;
        }

        var releases = (layerCtx as ITargetLayerLifetime)?.PendingLayerReleases;
        if (child._layerReleases != releases)
            child.RetireLayer();

        nint layer = child._cachedLayer;
        if (layer == 0 || child._layerContentDirty || child._layerRasterScale != rasterScale ||
            child._layerRasterOrientation != orientation ||
            !SamePhase(child._layerRasterPhase.X, phase.X) || !SamePhase(child._layerRasterPhase.Y, phase.Y))
        {
            var savedOffset = offsetContext.Offset;
            offsetContext.Offset = childOffset;
            nint realized;
            try { realized = layerCtx.BeginLayerCapture(layer, worldBounds, transform, originX, originY); }
            catch { offsetContext.Offset = savedOffset; throw; }
            if (realized == 0)
            {
                offsetContext.Offset = savedOffset;
                if (child._isCompositorBoundary) Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.CB_REFUSED);
                // A refused handle must not stay cached. After device-lost
                // recovery, a stale-device layer that escaped the recovery
                // sweep (subtree detached at recovery time, reattached later)
                // is refused by the native generation guard FOREVER — keeping
                // it would leak the native wrapper and pin the removed device
                // in memory. Transient refusals (nested capture, ancestor
                // state) only lose a texture that re-realizes next frame.
                if (layer != 0)
                    ReleaseLayerIfAny(child);
                return false; // ancestor transform/opacity, nested capture, or unsupported → fall back
            }

            // Register before rendering. A child may detach during capture
            // or rendering may throw before the layer can be composited.
            child._cachedLayer = realized;
            child._layerReleases = releases;
            if (releases != null)
                child.MarkTargetLayers();
            try
            {
                try { child.Render(drawingContext); }
                finally { layerCtx.EndLayerCapture(realized); }
            }
            catch
            {
                child.RetireLayer();
                throw;
            }
            finally
            {
                offsetContext.Offset = savedOffset;
            }
            if (child._cachedLayer != realized) return true;
            child._layerContentDirty = false;
            child._layerRasterPhase = phase;
            child._layerRasterScale = rasterScale;
            child._layerRasterOrientation = orientation;
            layer = realized;
        }

        // Composite the cached layer with the live transform + opacity at the
        // child's exact z-order slot. Offset = childOffset so the transform is
        // composed around (childOffset + origin) in screen space, matching the
        // normal child path.
        var saved = offsetContext.Offset;
        offsetContext.Offset = childOffset;
        layerCtx.CompositeLayer(layer, worldBounds, opacity, transform, originX, originY);
        offsetContext.Offset = saved;

        // The composite path skips child.Render, so stamp idle-tracking directly
        // (and notify the reclaimer observer) — otherwise a child composited every
        // frame would look "idle" and get its layer/cache evicted mid-animation.
        child._lastRenderedTickMs = Environment.TickCount64;
        VisualRenderedObserver?.Invoke(child);
        if (child._isCompositorBoundary) Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.LAYER_OK);
        return true;
    }

    // 元素或任意后代是否带活动 effect 或 RenderSize 之外的墨迹（outline 环 / LiquidGlass
    // 阴影）。effect 通过 offscreen capture 渲染，而 offscreen capture 不能嵌套进
    // retained-layer capture（见 TryCompositeChildLayer 的说明）；extra ink 会被恰好按
    // (childOffset, RenderSize) 开的 layer 贴图边界裁掉。两者都必须退出 retained 合成。
    // 只在已判定 eligible 的动画容器上调用，递归开销可控。
    private static bool SubtreeHasEffectOrExtraInk(Visual visual)
    {
        if (visual is UIElement ue &&
            ((ue.Effect is IEffect e && e.HasEffect) || ue.GetExtraDirtyPadding() > 0))
            return true;
        int n = visual.InternalVisualChildrenCount;
        for (int i = 0; i < n; i++)
        {
            var c = visual.InternalGetVisualChild(i);
            if (c != null && SubtreeHasEffectOrExtraInk(c))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Does any DESCENDANT carry a render transform that is not a pure translate
    /// (scale / rotate / skew)? Such a subtree must not become a retained layer.
    /// </summary>
    /// <remarks>
    /// Same shape of hazard as <see cref="SubtreeHasEffect"/>, different mechanism.
    /// A non-translate transform is pushed onto the NATIVE matrix stack, and
    /// <c>RenderTargetDrawingContext.PushTransform</c> conjugates it as
    /// <c>T(-Offset) * M * T(+Offset)</c> so it applies in local space while draw
    /// coordinates stay absolute. Inside a retained-layer capture the render target has
    /// been rebased to the layer's origin, so those absolute coordinates arrive shifted by
    /// <c>-layerOrigin</c> while the conjugated matrix still pins its fixed point at the
    /// absolute <c>Offset</c>. The scale is therefore composed about the wrong point and the
    /// captured content lands at <c>(1-scale) * layerOrigin</c> from where layout put it.
    ///
    /// <para>Measured in the XAML designer, whose preview is a <c>ScaleTransform</c> (zoom)
    /// nested inside a pan <c>TranslateTransform</c> that is itself layer-eligible: preview
    /// content correct at 100%, shifted down-right at 50%, shifted up-left at 200%, while
    /// layout stayed correct throughout. <c>JALIUM_DISABLE_RETAINED_LAYERS=1</c> made it
    /// correct at every zoom. A <c>DropShadowEffect</c> in the subtree also hid it, via the
    /// <see cref="SubtreeHasEffect"/> exclusion above — which is why removing an unrelated
    /// shadow appeared to "break" the designer.</para>
    ///
    /// <para>The child's OWN transform is already screened by
    /// <see cref="TransformWouldRescaleRetainedLayer"/> / <see cref="TransformHasRotationOrSkew"/>;
    /// this walk covers the descendants that render INSIDE the capture. Pure translates are
    /// fine: they fold into the managed <c>Offset</c> and never touch the native matrix.</para>
    /// </remarks>
    private static bool SubtreeHasNonTranslateTransform(Visual visual)
    {
        int n = visual.InternalVisualChildrenCount;
        for (int i = 0; i < n; i++)
        {
            var c = visual.InternalGetVisualChild(i);
            if (c == null) continue;
            if (c is UIElement ce && (Styling.CssTransform3D.Needs3DRendering(ce) || (ce.EffectiveRenderTransform is { } t && !IsPureTranslate(t))))
                return true;
            if (SubtreeHasNonTranslateTransform(c))
                return true;
        }
        return false;
    }

    /// <summary>A transform whose linear part is the identity — i.e. translation only.</summary>
    internal static bool IsPureTranslate(Transform transform)
    {
        var m = transform.Value;
        const double epsilon = 1e-6;
        return Math.Abs(m.M11 - 1.0) <= epsilon && Math.Abs(m.M12) <= epsilon
            && Math.Abs(m.M21) <= epsilon && Math.Abs(m.M22 - 1.0) <= epsilon;
    }

    private void RenderContentsChildren(DrawingContext context)
    {
        Jalium.UI.Controls.CssInlineSelectionPainter.Paragraph(this, context, () =>
            Jalium.UI.Controls.CssInlineSelectionPainter.Children(this, context, () =>
            {
                foreach (var child in new Styling.CssPanelChildren((FrameworkElement)this))
                    RenderChildVisualInline(context, child);
            }));
    }

    private bool RenderVisualChildren(DrawingContext context, bool suppressOwnPaint)
    {
        if (this is FrameworkElement skipped && Styling.CssContainmentProperties.IsContentSkipped(skipped)) return false;
        if (Styling.CssTransform3D.SuppressesChildrenOf(this))
            return false;
        using var positioned = Styling.CssPositionedLayout.PaintChildren(this);
        var table = positioned is null ? Styling.CssTableLayout.CaptionPaintChildren(this) : null;
        var count = positioned?.Count ?? table?.Length ?? InternalVisualChildrenCount;
        if (Jalium.UI.Controls.CssInlineSelectionPainter.NeedsParagraphPass(this))
        {
            return RenderParagraphChildren(context, suppressOwnPaint, positioned, table, count);
        }

        // Ordinary controls need neither pseudo-line passes nor shared selection
        // groups. Keep their traversal free of per-visual delegate/closure chains.
        bool background = false, border = false;
        RenderVisualChildrenCore(context, suppressOwnPaint, positioned, table, count, ref background, ref border);
        if (!suppressOwnPaint) Styling.CssTableLayout.PaintGridBeforeChild(this, null, context, ref background, ref border);
        return border;
    }

    private bool RenderParagraphChildren(DrawingContext context, bool suppressOwnPaint,
        Styling.CssPositionedLayout.PaintChildList? positioned, Visual[]? table, int count)
    {
        bool background = false, border = false;
        Jalium.UI.Controls.CssInlineSelectionPainter.Paragraph(this, context, () =>
            Jalium.UI.Controls.CssInlineSelectionPainter.Children(this, context, () =>
                RenderVisualChildrenCore(context, suppressOwnPaint, positioned, table, count, ref background, ref border)));
        if (!suppressOwnPaint) Styling.CssTableLayout.PaintGridBeforeChild(this, null, context, ref background, ref border);
        return border;
    }

    private void RenderVisualChildrenCore(DrawingContext context, bool suppressOwnPaint,
        Styling.CssPositionedLayout.PaintChildList? positioned, Visual[]? table, int count,
        ref bool background, ref bool border)
    {
        for (int i = 0; i < count && (positioned is not null || i < InternalVisualChildrenCount); i++)
        {
            var child = positioned is not null ? positioned[i].Visual : table is not null ? table[i] : InternalGetVisualChild(i);
            if (child is null) continue;
            if (!suppressOwnPaint) Styling.CssTableLayout.PaintGridBeforeChild(this, child, context, ref background, ref border);
            if (positioned is not null && positioned[i].Promoted)
            {
                Styling.CssPositionedLayout.RenderPromoted(this, context, positioned[i]);
                continue;
            }
            // The template root was already painted by RenderTemplatedBackground.
            if (child.IsTemplatedRoot) continue;
            var clip = this is UIElement owner ? owner.GetAdditionalChildLayoutClip(child) : null;
            clip ??= Styling.CssTableLayout.GridChildClip(this, child);
            if (clip is not null && context is IClipDrawingContext clipped)
            {
                clipped.PushClip(clip);
                try { RenderChildVisualInline(context, child); }
                finally { clipped.Pop(); }
            }
            else RenderChildVisualInline(context, child);
        }
    }

    /// <summary>
    /// Renders a single child visual inline, applying the same offset, clip,
    /// opacity and render-transform handling that <see cref="RenderDirect"/>
    /// uses for the normal children loop.
    /// </summary>
    /// <remarks>
    /// Extracted so that <see cref="RenderTemplatedBackground"/> overrides
    /// (most importantly <c>Control.RenderTemplatedBackground</c>) can paint
    /// the template root with identical ambient state — same offset push,
    /// same viewport-cull, same opacity / transform stack — as the regular
    /// child loop. Without that, a template root painted as a background
    /// would skip viewport culling or render-transform application and drift
    /// from how a normal child of the same control would behave.
    /// </remarks>
    /// <param name="drawingContext">The live drawing context.</param>
    /// <param name="child">The child visual to render.</param>
    /// <returns>
    /// <see langword="true"/> if the child was rendered; <see langword="false"/>
    /// if it was culled (invisible, viewport-clipped, etc.).
    /// </returns>
    internal bool RenderChildVisualInline(DrawingContext drawingContext, Visual child)
    {
        if (Styling.CssPositionedLayout.DefersPaint(child)) return false;
        if (child is UIElement uiVisibility && uiVisibility.Visibility != Visibility.Visible)
        {
            return false;
        }

        if (child is UIElement uiChild && drawingContext is IOffsetDrawingContext offsetContext)
        {
            // A fully transparent subtree cannot contribute a pixel. Cull it
            // before bounds work and before walking its retained drawing tree.
            var childOpacity = uiChild.Opacity;
            if (childOpacity <= 0 && !CssBackgroundTextClip.Active)
            {
                return false;
            }

            var bounds = uiChild.VisualBounds;
            var savedOffset = offsetContext.Offset;
            var ro = uiChild.RenderOffset;
            var childOffset = new Point(
                savedOffset.X + bounds.X + ro.X,
                savedOffset.Y + bounds.Y + ro.Y);

            if (!ShouldRenderChild(drawingContext, uiChild, childOffset, out var needs3DRendering))
            {
                return false;
            }

            if (!Styling.CssTransform3D.IsActivePlane(child) &&
                (needs3DRendering ?? Styling.CssTransform3D.Needs3DRendering(uiChild)))
            {
                return Styling.CssTransform3D.RenderChild3D(drawingContext, uiChild, savedOffset);
            }

            // Damage-driven composited-animation fast path: if this child's CONTENT
            // is clean and it is animating Opacity/RenderTransform, composite its
            // cached GPU layer (one transformed quad) instead of re-walking and
            // re-emitting the whole subtree. Transparently falls back when not
            // eligible or unsupported by the backend.
            var childRenderTransform = uiChild.EffectiveRenderTransform;
            // An existing layer still needs the eligibility checks so it can be released.
            var canUseLayer = uiChild._cachedLayer != 0 || uiChild._isCompositorBoundary ||
                (childRenderTransform is not null || childOpacity < 1) && uiChild.InternalVisualChildrenCount > 0;
            if (canUseLayer && !CssBackgroundTextClip.Active && !Jalium.UI.Controls.CssFirstLinePainter.Active &&
                !Jalium.UI.Controls.CssInlineSelectionPainter.Active && !Styling.CssDisplayProperties.HasVisibilityStyleOnPath(uiChild) &&
                TryCompositeChildLayer(drawingContext, uiChild, childOffset, childRenderTransform, childOpacity))
            {
                return true;
            }

            offsetContext.Offset = new Point(
                childOffset.X,
                childOffset.Y);

            var pushedOpacity = false;
            if (childOpacity < 1.0 && drawingContext is IOpacityDrawingContext opacityContext)
            {
                opacityContext.PushOpacity(childOpacity);
                pushedOpacity = true;
            }

            // Apply the child's RenderTransform around its RenderTransformOrigin so that
            // transforms declared on elements (e.g. ScaleTransform for zoom, RotateTransform
            // for animations) actually affect the rendered subtree. Without this the
            // RenderTransform DP would be a no-op during live drawing, matching the
            // behavior already implemented in RenderTargetBitmap for offscreen capture.
            var pushedTransform = false;
            if (childRenderTransform != null && drawingContext is ITransformDrawingContext transformContext)
            {
                var origin = uiChild.RenderTransformOrigin;
                var size = uiChild.RenderSize;
                var originX = origin.X * size.Width;
                var originY = origin.Y * size.Height;
                transformContext.PushTransform(childRenderTransform, originX, originY);
                pushedTransform = true;
            }

            try { child.Render(drawingContext); }
            finally
            {
                if (pushedTransform && drawingContext is ITransformDrawingContext transformContextPop)
                    transformContextPop.PopTransform();
                if (pushedOpacity && drawingContext is IOpacityDrawingContext opacityContext2)
                    opacityContext2.PopOpacity();
                offsetContext.Offset = savedOffset;
            }
            return true;
        }

        child.Render(drawingContext);
        return true;
    }

    /// <summary>
    /// Hook for rendering a control template's root visual as a BACKGROUND
    /// layer, BEFORE this visual's own <see cref="OnRender"/> runs.
    /// </summary>
    /// <remarks>
    /// Templated controls render in two layers:
    /// <list type="number">
    /// <item>
    /// The <c>ControlTemplate</c> root (background / border / corner-radius
    /// decoration) is painted first by this method.
    /// </item>
    /// <item>
    /// The control's own <see cref="OnRender"/> then paints on top of that
    /// background — this matters for self-drawing controls (charts, diagrams,
    /// custom visualisations) that have an opaque template background. With
    /// the default WPF-style order (OnRender first, then children), the
    /// template root would be painted on top of OnRender and obscure its
    /// output entirely. This hook inverts that ordering for template roots
    /// specifically without affecting normal visual children.
    /// </item>
    /// </list>
    /// </remarks>
    /// <param name="drawingContext">The drawing context.</param>
    protected virtual void RenderTemplatedBackground(DrawingContext drawingContext)
    {
    }

    /// <summary>
    /// Override to provide custom rendering.
    /// </summary>
    /// <param name="drawingContext">The drawing context.</param>
    protected virtual void OnRender(DrawingContext drawingContext)
    {
    }

    /// <summary>Determines whether this visual is an ancestor of the specified object.</summary>
    public bool IsAncestorOf(DependencyObject descendant)
    {
        ArgumentNullException.ThrowIfNull(descendant);

        for (Visual? current = descendant as Visual; current != null; current = current.InternalVisualParent)
        {
            if (ReferenceEquals(current.InternalVisualParent, this))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Determines whether this visual is a descendant of the specified object.</summary>
    public bool IsDescendantOf(DependencyObject ancestor)
    {
        ArgumentNullException.ThrowIfNull(ancestor);
        return ancestor is Visual visual && visual.IsAncestorOf(this);
    }

    /// <summary>Finds the nearest visual ancestor shared with the specified object.</summary>
    public DependencyObject? FindCommonVisualAncestor(DependencyObject otherVisual)
    {
        ArgumentNullException.ThrowIfNull(otherVisual);

        if (otherVisual is not Visual other)
        {
            return null;
        }

        var ancestors = new HashSet<Visual>();
        for (Visual? current = this; current != null; current = current.InternalVisualParent)
        {
            ancestors.Add(current);
        }

        for (Visual? current = other; current != null; current = current.InternalVisualParent)
        {
            if (ancestors.Contains(current))
            {
                return current;
            }
        }

        return null;
    }

    /// <summary>Transforms a point from this visual's coordinates to screen coordinates.</summary>
    public Point PointToScreen(Point point)
    {
        Point rootPoint = GetTransformToRoot()?.Transform(point) ?? point;
        IWindowHost? host = FindWindowHost();
        if (host is null || host.Handle == nint.Zero)
        {
            return rootPoint;
        }

        double scale = host.DpiScale > 0.0 ? host.DpiScale : 1.0;
        if (OperatingSystem.IsMacOS() && host.TryGetClientOriginOnScreen(out Point origin))
            return new Point(origin.X + rootPoint.X * scale, origin.Y + rootPoint.Y * scale);
        if (!OperatingSystem.IsWindows()) return rootPoint;
        var nativePoint = new Interop.Win32.POINT
        {
            X = checked((int)Math.Round(rootPoint.X * scale)),
            Y = checked((int)Math.Round(rootPoint.Y * scale)),
        };
        _ = Interop.Win32.Win32Methods.ClientToScreen(host.Handle, ref nativePoint);
        return new Point(nativePoint.X, nativePoint.Y);
    }

    /// <summary>Transforms a point from screen coordinates to this visual's coordinates.</summary>
    public Point PointFromScreen(Point point)
    {
        Point rootPoint = point;
        IWindowHost? host = FindWindowHost();
        if (host is not null && host.Handle != nint.Zero && OperatingSystem.IsMacOS() &&
            host.TryGetClientOriginOnScreen(out Point origin))
        {
            double scale = host.DpiScale > 0.0 ? host.DpiScale : 1.0;
            rootPoint = new Point((point.X - origin.X) / scale, (point.Y - origin.Y) / scale);
        }
        if (host is not null && host.Handle != nint.Zero && OperatingSystem.IsWindows())
        {
            var nativePoint = new Interop.Win32.POINT
            {
                X = checked((int)Math.Round(point.X)),
                Y = checked((int)Math.Round(point.Y)),
            };
            _ = Interop.Win32.Win32Methods.ScreenToClient(host.Handle, ref nativePoint);
            double scale = host.DpiScale > 0.0 ? host.DpiScale : 1.0;
            rootPoint = new Point(nativePoint.X / scale, nativePoint.Y / scale);
        }

        GeneralTransform? inverse = GetTransformToRoot()?.Inverse;
        return inverse?.Transform(rootPoint) ?? rootPoint;
    }

    /// <summary>Returns the transform from this visual to an ancestor visual.</summary>
    public GeneralTransform TransformToAncestor(Visual ancestor)
    {
        ArgumentNullException.ThrowIfNull(ancestor);
        if (!ReferenceEquals(this, ancestor) && !ancestor.IsAncestorOf(this))
        {
            throw new InvalidOperationException("The specified visual is not an ancestor of this visual.");
        }

        return TransformToVisual(ancestor) ?? new MatrixTransform(Matrix.Identity);
    }

    /// <summary>
    /// Returns a transform from this two-dimensional visual into an ancestor 3-D visual when
    /// this visual is hosted by a Viewport2DVisual3D in that ancestor's subtree.
    /// </summary>
    public GeneralTransform2DTo3D TransformToAncestor(Visual3D ancestor)
    {
        ArgumentNullException.ThrowIfNull(ancestor);

        Viewport2DVisual3D? host = FindVisual3DHost(ancestor, this);
        if (host?.Visual is not Visual hostedRoot)
        {
            throw new InvalidOperationException(
                "This visual is not hosted below the specified Visual3D ancestor.");
        }

        GeneralTransform transform2D = ReferenceEquals(this, hostedRoot)
            ? new MatrixTransform(Matrix.Identity)
            : TransformToAncestor(hostedRoot);
        GeneralTransform3D transform3D = host.TransformToAncestor(ancestor);
        return new GeneralTransform2DTo3D(transform2D, host, transform3D);
    }

    /// <summary>Returns the transform from this visual to a descendant visual.</summary>
    public GeneralTransform TransformToDescendant(Visual descendant)
    {
        ArgumentNullException.ThrowIfNull(descendant);
        if (!ReferenceEquals(this, descendant) && !IsAncestorOf(descendant))
        {
            throw new InvalidOperationException("The specified visual is not a descendant of this visual.");
        }

        return TransformToVisual(descendant) ?? new MatrixTransform(Matrix.Identity);
    }

    /// <summary>Called when the DPI used to render this visual changes.</summary>
    protected virtual void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
    }

    internal DpiScale DpiScale => _dpiScale;

    internal void SetRootDpi(DpiScale dpiScale)
    {
        if (_dpiScale == dpiScale)
        {
            return;
        }

        DpiScale oldDpi = _dpiScale;
        _dpiScale = dpiScale;
        OnDpiChanged(oldDpi, dpiScale);
        Jalium.UI.Styling.CssDocumentConsumers.RootDpiChanged(this);
        if (this is FrameworkElement { FrameworkParent: null,
                CssRuntimeState: { ObservesViewport: true } } root)
            Styling.CssEvaluationScheduler.InvalidateSubtree(root);
        SetRenderDirty();
    }

    private IWindowHost? FindWindowHost()
    {
        for (Visual? current = this; current != null; current = current.InternalVisualParent)
        {
            if (current is IWindowHost host)
            {
                return host;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns a transform that can be used to transform coordinates from this Visual to the specified Visual.
    /// </summary>
    /// <param name="visual">The Visual to transform coordinates to.</param>
    /// <returns>A GeneralTransform that can be used to transform coordinates.</returns>
    public GeneralTransform? TransformToVisual(Visual? visual)
    {
        if (visual == null)
        {
            // Transform to root coordinates
            return GetTransformToRoot();
        }

        if (this is UIElement thisUi && visual.IsAncestorOf(this) &&
            Styling.CssTransform3D.ChainHas3DTransform(thisUi, visual))
        {
            return Styling.CssTransform3D.GetGeneralTransformTo(thisUi, visual, includeRenderOffset: true);
        }

        if (visual is UIElement targetUi && IsAncestorOf(visual) &&
            Styling.CssTransform3D.ChainHas3DTransform(targetUi, this))
        {
            return Styling.CssTransform3D.GetGeneralTransformTo(targetUi, this, includeRenderOffset: true).Inverse;
        }

        // Get transforms from both visuals to the root
        var thisToRoot = GetTransformToRoot();
        var targetToRoot = visual.GetTransformToRoot();

        if (thisToRoot == null || targetToRoot == null)
            return null;

        // Combine: this -> root -> target (using inverse of target -> root)
        var targetInverse = targetToRoot.Inverse;
        if (targetInverse == null)
            return thisToRoot;

        var group = new GeneralTransformGroup();
        group.Children.Add(thisToRoot);
        group.Children.Add(targetInverse);
        return group;
    }

    private static Viewport2DVisual3D? FindVisual3DHost(Visual3D current, Visual reference)
    {
        if (current is Viewport2DVisual3D host && host.Visual is Visual root &&
            (ReferenceEquals(root, reference) || root.IsAncestorOf(reference)))
        {
            return host;
        }

        foreach (Visual3D child in current.InternalChildren)
        {
            Viewport2DVisual3D? found = FindVisual3DHost(child, reference);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Gets the transform from this visual to the root of the visual tree.
    /// </summary>
    /// <remarks>
    /// Transform-aware: composes the full local→root affine matrix (each level's
    /// <see cref="VisualBounds"/> + <c>RenderOffset</c> + <c>RenderTransform</c> about its scaled
    /// <c>RenderTransformOrigin</c>), reusing the authoritative <see cref="UIElement.GetRenderMatrix"/>
    /// — the SAME row-vector composition and stop-at-<see cref="IWindowHost"/> boundary pinned by
    /// <c>RenderBoundsTransformTests</c>. The previous implementation summed <see cref="VisualBounds"/>
    /// translation only, so <see cref="TransformToVisual"/> silently ignored any scale/rotate on the
    /// chain (e.g. inside a <c>Viewbox</c>). When no <c>RenderTransform</c> is present anywhere on the
    /// chain the resulting matrix is a pure translation, numerically identical to the old behavior.
    /// </remarks>
    private GeneralTransform? GetTransformToRoot()
    {
        // Only UIElements contribute layout offset / render transforms; other visuals are
        // pass-through (identity). GetRenderMatrix already walks the whole chain up to the window.
        if (this is UIElement uiElement)
        {
            if (Styling.CssTransform3D.ChainHas3DTransform(uiElement))
                return Styling.CssTransform3D.GetGeneralTransformTo(uiElement, null, includeRenderOffset: true);
            return new MatrixTransform(uiElement.GetRenderMatrix());
        }

        return new MatrixTransform(Matrix.Identity);
    }
}
