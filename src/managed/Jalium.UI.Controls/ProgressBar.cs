using Jalium.UI.Controls.Themes;
using Jalium.UI.Media;
using Jalium.UI.Styling;

namespace Jalium.UI.Controls;

/// <summary>
/// Indicates the progress of an operation.
/// </summary>
public class ProgressBar : Primitives.RangeBase
{
    static ProgressBar()
    {
        MaximumProperty.OverrideMetadata(typeof(ProgressBar), new FrameworkPropertyMetadata(100.0));
    }

    /// <inheritdoc />
    protected override Jalium.UI.Automation.Peers.AutomationPeer? OnCreateAutomationPeer()
    {
        return new Jalium.UI.Automation.Peers.ProgressBarAutomationPeer(this);
    }

    // Cached brushes for OnRender
    private static readonly SolidColorBrush s_trackBrush = new(Color.FromRgb(45, 45, 45));
    private static readonly SolidColorBrush s_accentBrush = new(ThemeColors.ProgressBarFill);
    private static readonly SolidColorBrush s_disabledAccentBrush = new(Color.FromRgb(90, 90, 90));
    private static readonly CornerRadius s_defaultCornerRadius = new(4);

    #region Dependency Properties

    /// <summary>
    /// Identifies the IsIndeterminate dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty IsIndeterminateProperty =
        DependencyProperty.Register(nameof(IsIndeterminate), typeof(bool), typeof(ProgressBar),
            new PropertyMetadata(false, OnIsIndeterminateChanged));

    /// <summary>
    /// Identifies the Orientation dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty OrientationProperty =
        DependencyProperty.Register(nameof(Orientation), typeof(Orientation), typeof(ProgressBar),
            new PropertyMetadata(Orientation.Horizontal, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the ProgressBrush dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public static readonly DependencyProperty ProgressBrushProperty =
        DependencyProperty.Register(nameof(ProgressBrush), typeof(Brush), typeof(ProgressBar),
            new PropertyMetadata(null, OnVisualPropertyChanged));

    #endregion

    #region CLR Properties

    /// <summary>
    /// Gets or sets whether the ProgressBar shows indeterminate progress.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool IsIndeterminate
    {
        get => (bool)GetValue(IsIndeterminateProperty)!;
        set => SetValue(IsIndeterminateProperty, value);
    }

    /// <summary>
    /// Gets or sets the orientation of the ProgressBar.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public Orientation Orientation
    {
        get => (Orientation)GetValue(OrientationProperty)!;
        set => SetValue(OrientationProperty, value);
    }

    /// <summary>
    /// Gets or sets the brush used for the progress indicator.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public Brush? ProgressBrush
    {
        get => (Brush?)GetValue(ProgressBrushProperty);
        set => SetValue(ProgressBrushProperty, value);
    }

    /// <summary>
    /// Gets the current progress as a percentage (0.0 to 1.0).
    /// </summary>
    public double Percentage
    {
        get
        {
            var range = Maximum - Minimum;
            if (range <= 0) return 0;
            return Math.Clamp((Value - Minimum) / range, 0, 1);
        }
    }

    #endregion

    #region Template Parts

    private FrameworkElement? _trackElement;
    private Border? _indicatorBorder;
    private Border? _cssBorderPainter;

    #endregion

    #region Constructor

    private double _indeterminateOffset = 0;
    private double _indeterminateDirection = 1.0;
    private const double IndeterminateBlockWidth = 0.3; // 30% of track width
    private const double IndeterminateSpeedPerSecond = 1.2; // Track lengths per second
    private const double MaxAnimationDeltaSeconds = 0.1; // Clamp to avoid huge jumps after stalls
    private const long AnimationUpdateIntervalMs = 1; // Uncapped by render speed (game-loop style)
    private bool _isAnimationSubscribed;
    private long _lastAnimationTickMs;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProgressBar"/> class.
    /// </summary>
    public ProgressBar()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    #endregion

    #region Template

    /// <inheritdoc />
    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        _trackElement = GetTemplateChild("PART_Track") as FrameworkElement;
        _indicatorBorder = GetTemplateChild("PART_Indicator") as Border;

        UpdateIndicator();
    }

    private void UpdateIndicator()
    {
        if (_indicatorBorder == null) return;

        var isVertical = Orientation == Orientation.Vertical;

        if (IsIndeterminate)
        {
            // For indeterminate mode, set indicator geometry once and animate offset per frame.
            var totalSize = GetTemplateContentExtent(isVertical);
            var indicatorSize = totalSize * IndeterminateBlockWidth;

            if (isVertical)
            {
                _indicatorBorder.Height = indicatorSize;
                _indicatorBorder.Width = double.NaN;
                _indicatorBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
                _indicatorBorder.VerticalAlignment = VerticalAlignment.Top;
            }
            else
            {
                _indicatorBorder.Width = indicatorSize;
                _indicatorBorder.Height = double.NaN;
                _indicatorBorder.HorizontalAlignment = HorizontalAlignment.Left;
                _indicatorBorder.VerticalAlignment = VerticalAlignment.Stretch;
            }

            UpdateIndeterminateRenderOffset();
        }
        else
        {
            // For determinate mode, set size based on percentage
            var totalSize = GetTemplateContentExtent(isVertical);
            var indicatorSize = totalSize * Percentage;

            if (isVertical)
            {
                _indicatorBorder.Height = indicatorSize;
                _indicatorBorder.Width = double.NaN;
                // Vertical progress fills from bottom to top
                _indicatorBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
                _indicatorBorder.VerticalAlignment = VerticalAlignment.Bottom;
            }
            else
            {
                _indicatorBorder.Width = indicatorSize;
                _indicatorBorder.Height = double.NaN;
                _indicatorBorder.HorizontalAlignment = HorizontalAlignment.Left;
                _indicatorBorder.VerticalAlignment = VerticalAlignment.Stretch;
            }
            _indicatorBorder.RenderOffset = default;
        }

        var border = BorderThickness;
        var padding = Padding;
        _indicatorBorder.Margin = UsesCssBoxGeometry()
            ? new Thickness(border.Left + padding.Left, border.Top + padding.Top,
                border.Right + padding.Right, border.Bottom + padding.Bottom)
            : default;
    }

    private double GetTemplateContentExtent(bool isVertical)
    {
        var extent = isVertical ? RenderSize.Height : RenderSize.Width;
        if (_trackElement == null)
            return extent;

        var border = BorderThickness;
        var padding = Padding;
        var inset = isVertical
            ? border.Top + border.Bottom + padding.Top + padding.Bottom
            : border.Left + border.Right + padding.Left + padding.Right;
        return Math.Max(0, extent - inset);
    }

    #endregion

    #region Animation

    private void StartIndeterminateAnimation()
    {
        if (_isAnimationSubscribed) return;

        // Use the centralized frame loop for maximum smoothness and to keep
        // animation updates synchronized with the render pipeline.
        CompositionTarget.Rendering += OnAnimationTick;
        CompositionTarget.Subscribe();
        _isAnimationSubscribed = true;
        _lastAnimationTickMs = Environment.TickCount64;
    }

    private void StopIndeterminateAnimation()
    {
        if (_isAnimationSubscribed)
        {
            CompositionTarget.Rendering -= OnAnimationTick;
            CompositionTarget.Unsubscribe();
            _isAnimationSubscribed = false;
        }
        _lastAnimationTickMs = 0;
        _indeterminateOffset = 0;
        _indeterminateDirection = 1.0;
        if (_indicatorBorder != null)
        {
            _indicatorBorder.RenderOffset = default;
        }
    }

    private void UpdateIndeterminateRenderOffset()
    {
        if (_indicatorBorder == null || !IsIndeterminate)
        {
            return;
        }

        var isVertical = Orientation == Orientation.Vertical;
        var totalSize = GetTemplateContentExtent(isVertical);
        var indicatorSize = totalSize * IndeterminateBlockWidth;
        var offset = (totalSize - indicatorSize) * _indeterminateOffset;

        _indicatorBorder.RenderOffset = isVertical
            ? new Point(0, offset)
            : new Point(offset, 0);
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (!IsIndeterminate) return;

        if (!ShouldRunIndeterminateAnimation(checkViewport: true))
        {
            StopIndeterminateAnimation();
            return;
        }

        long nowMs = Environment.TickCount64;
        if (_lastAnimationTickMs <= 0)
        {
            _lastAnimationTickMs = nowMs;
            return;
        }

        long elapsedMs = nowMs - _lastAnimationTickMs;
        if (elapsedMs < AnimationUpdateIntervalMs)
        {
            return;
        }
        _lastAnimationTickMs = nowMs;

        // Time-based movement keeps animation speed stable across frame/GPU changes.
        double deltaSeconds = Math.Clamp(elapsedMs / 1000.0, 0.0, MaxAnimationDeltaSeconds);
        if (deltaSeconds <= 0)
        {
            return;
        }

        var next = _indeterminateOffset + (IndeterminateSpeedPerSecond * deltaSeconds * _indeterminateDirection);
        while (next > 1.0 || next < 0.0)
        {
            if (next > 1.0)
            {
                next = 2.0 - next;
                _indeterminateDirection = -1.0;
            }
            else
            {
                next = -next;
                _indeterminateDirection = 1.0;
            }
        }
        _indeterminateOffset = next;

        UpdateIndeterminateRenderOffset();
        InvalidateVisual();
    }

    #endregion

    #region Layout

    /// <inheritdoc />
    protected override void OnSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnSizeChanged(sizeInfo);

        // UpdateIndicator reads RenderSize to compute the indicator's content-box extent.
        // Property change callbacks fire BEFORE layout, so RenderSize is (0,0) at that point.
        // OnSizeChanged fires INSIDE ArrangeCore AFTER _renderSize is set (WPF pattern),
        // so RenderSize is correct here. The LayoutManager's iterative loop
        // will re-process the indicator's measure/arrange in the same layout pass.
        UpdateIndicator();
    }

    /// <inheritdoc />
    protected override void OnVisualParentChanged(Visual? oldParent)
    {
        base.OnVisualParentChanged(oldParent);
        UpdateIndeterminateAnimationState();
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        // MUST measure template children (PART_Track with PART_Indicator)
        // so they get the correct PreviousAvailableSize for subsequent re-layout.
        // Without this, the indicator border never gets properly measured.
        base.MeasureOverride(availableSize);

        // ProgressBar returns its own desired size (not template root's).
        var cssEdges = UsesCssBoxGeometry();
        var horizontalEdges = cssEdges ? BorderThickness.TotalWidth + Padding.TotalWidth : 0;
        var verticalEdges = cssEdges ? BorderThickness.TotalHeight + Padding.TotalHeight : 0;
        if (Orientation == Orientation.Horizontal)
        {
            var height = double.IsNaN(Height) || Height <= 0 ? 8 : Height;
            return new Size(Math.Min(availableSize.Width,
                double.IsPositiveInfinity(availableSize.Width) ? 200 + horizontalEdges : availableSize.Width),
                height + verticalEdges);
        }
        else
        {
            var width = double.IsNaN(Width) || Width <= 0 ? 8 : Width;
            return new Size(width + horizontalEdges, Math.Min(availableSize.Height,
                double.IsPositiveInfinity(availableSize.Height) ? 200 + verticalEdges : availableSize.Height));
        }
    }

    #endregion

    #region Rendering

    /// <inheritdoc />
    protected override void OnRender(DrawingContext drawingContext)
    {
        // Template-based rendering: indicator is updated from property change callbacks
        // and animation ticks (NOT here). Modifying _indicatorBorder.Width during OnRender
        // triggers InvalidateMeasure, but UpdateLayout() already ran for this frame,
        // so the new width wouldn't take effect until the NEXT frame 闁?causing a 1-frame
        // delay where the indicator renders at its old size (often 0).
        if (_indicatorBorder != null)
            return;

        var dc = drawingContext;

        var bounds = new Rect(0, 0, RenderSize.Width, RenderSize.Height);
        var border = BorderThickness;
        var padding = Padding;
        var cssEdges = UsesCssBoxGeometry();
        var progressBounds = cssEdges
            ? ControlRenderGeometry.GetContentRect(bounds, new Thickness(
                border.Left + padding.Left, border.Top + padding.Top,
                border.Right + padding.Right, border.Bottom + padding.Bottom))
            : bounds;
        var cornerRadius = ResolveCornerRadius();

        // Draw track background
        if (Background is { } background)
        {
            if (cssEdges)
            {
                var radii = CssBorderRadiusProperties.Get(this)?.Resolve(RenderSize) ??
                    CssBackgroundPainter.CircularRadii(cornerRadius).Normalize(RenderSize);
                var shape = new CssRoundedRectangleGeometry(bounds, radii);
                if (!CssBackgroundPainter.TryDraw(this, BackgroundProperty,
                        background, dc, bounds, radii, border, padding,
                        brush => dc.DrawGeometry(brush, null, shape)))
                    dc.DrawGeometry(background, null, shape);
            }
            else
                dc.DrawRoundedRectangle(background, null, bounds, cornerRadius);
        }
        else if (GetEffectiveValueLayer(BackgroundProperty) is not
                     (DependencyValueStore.Layer.CssBase or DependencyValueStore.Layer.CssState))
        {
            dc.DrawRoundedRectangle(ResolveTrackBrush(), null, progressBounds, cornerRadius);
        }

        // Draw progress
        var progressBrush = ResolveProgressBrush();

        if (IsIndeterminate)
        {
            DrawIndeterminateProgress(dc, progressBounds, progressBrush, cornerRadius);
        }
        else
        {
            DrawDeterminateProgress(dc, progressBounds, progressBrush, cornerRadius);
        }
    }

    protected override void OnPostRender(DrawingContext drawingContext)
    {
        base.OnPostRender(drawingContext);
        // Loaded can fire before a whole subtree reaches its window. The
        // post-render hook also runs when a scroll replays cached commands.
        if (!_isAnimationSubscribed && IsIndeterminate && ShouldRunIndeterminateAnimation(checkViewport: true))
            StartIndeterminateAnimation();

        if (_indicatorBorder == null || (UsesCssBoxGeometry() && _trackElement is not Border))
            CssBorderAdornment.Draw(this, drawingContext, ref _cssBorderPainter);
    }

    private bool UsesCssBoxGeometry()
        => GetEffectiveValueLayer(BorderThicknessProperty) is
               DependencyValueStore.Layer.CssBase or DependencyValueStore.Layer.CssState ||
           GetEffectiveValueLayer(PaddingProperty) is
               DependencyValueStore.Layer.CssBase or DependencyValueStore.Layer.CssState ||
           GetEffectiveValueLayer(BackgroundProperty) is
               DependencyValueStore.Layer.CssBase or DependencyValueStore.Layer.CssState ||
           CssBorderRadiusProperties.Get(this) is not null;

    private Brush ResolveTrackBrush()
    {
        return Background
            ?? ResolveThemeBrush("SliderTrack", s_trackBrush, "ControlBackground");
    }

    private Brush ResolveProgressBrush()
    {
        if (ProgressBrush != null)
        {
            return ProgressBrush;
        }

        if (HasLocalValue(Control.ForegroundProperty) && Foreground != null)
        {
            return Foreground;
        }

        return IsEnabled
            ? ResolveThemeBrush("AccentBrush", s_accentBrush, "AccentFillColorDefaultBrush")
            : ResolveThemeBrush("AccentBrushDisabled", s_disabledAccentBrush, "AccentFillColorDisabledBrush");
    }

    private CornerRadius ResolveCornerRadius()
    {
        var radius = CornerRadius;
        if (radius.TopLeft > 0 || radius.TopRight > 0 || radius.BottomRight > 0 || radius.BottomLeft > 0)
        {
            return radius;
        }

        return s_defaultCornerRadius;
    }

    private Brush ResolveThemeBrush(string resourceKey, Brush fallback, string? secondaryResourceKey = null)
    {
        if (TryFindResource(resourceKey) is Brush brush)
        {
            return brush;
        }

        if (secondaryResourceKey != null && TryFindResource(secondaryResourceKey) is Brush secondaryBrush)
        {
            return secondaryBrush;
        }

        var app = Jalium.UI.Application.Current;
        if (app?.Resources != null)
        {
            if (app.Resources.TryGetValue(resourceKey, out var appResource) && appResource is Brush appBrush)
            {
                return appBrush;
            }

            if (secondaryResourceKey != null &&
                app.Resources.TryGetValue(secondaryResourceKey, out var secondaryAppResource) &&
                secondaryAppResource is Brush secondaryAppBrush)
            {
                return secondaryAppBrush;
            }
        }

        return fallback;
    }

    private void DrawDeterminateProgress(DrawingContext dc, Rect bounds, Brush progressBrush, CornerRadius cornerRadius)
    {
        var percentage = Percentage;
        if (percentage <= 0) return;

        Rect progressRect;
        if (Orientation == Orientation.Horizontal)
        {
            var progressWidth = bounds.Width * percentage;
            progressRect = new Rect(bounds.Left, bounds.Top, progressWidth, bounds.Height);
        }
        else
        {
            var progressHeight = bounds.Height * percentage;
            progressRect = new Rect(bounds.Left, bounds.Bottom - progressHeight, bounds.Width, progressHeight);
        }

        dc.DrawRoundedRectangle(progressBrush, null, progressRect, cornerRadius);
    }

    private void DrawIndeterminateProgress(DrawingContext dc, Rect bounds, Brush progressBrush, CornerRadius cornerRadius)
    {
        // Draw an animated block that moves across the track
        var blockSize = Orientation == Orientation.Horizontal
            ? bounds.Width * IndeterminateBlockWidth
            : bounds.Height * IndeterminateBlockWidth;

        Rect progressRect;
        if (Orientation == Orientation.Horizontal)
        {
            var x = bounds.Left + (bounds.Width - blockSize) * _indeterminateOffset;
            progressRect = new Rect(x, bounds.Top, blockSize, bounds.Height);
        }
        else
        {
            var y = bounds.Top + (bounds.Height - blockSize) * _indeterminateOffset;
            progressRect = new Rect(bounds.Left, y, bounds.Width, blockSize);
        }

        dc.DrawRoundedRectangle(progressBrush, null, progressRect, cornerRadius);
    }

    /// <summary>
    /// Updates the indeterminate animation offset.
    /// Call this method periodically to animate the indeterminate progress.
    /// </summary>
    public void UpdateIndeterminateAnimation(double offset)
    {
        _indeterminateOffset = Math.Clamp(offset, 0, 1);
        if (IsIndeterminate)
        {
            UpdateIndicator();
            InvalidateVisual();
        }
    }

    #endregion

    #region Property Changed Callbacks

    private static void OnIsIndeterminateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ProgressBar progressBar)
        {
            progressBar.UpdateIndeterminateAnimationState();
            progressBar.UpdateIndicator();
            progressBar.InvalidateVisual();
        }
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (e.Property == VisibilityProperty)
        {
            UpdateIndeterminateAnimationState();
        }
        else if (e.Property == BorderThicknessProperty || e.Property == PaddingProperty)
        {
            UpdateIndicator();
        }
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        UpdateIndeterminateAnimationState();
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        StopIndeterminateAnimation();
    }

    private void UpdateIndeterminateAnimationState()
    {
        if (ShouldRunIndeterminateAnimation(checkViewport: OperatingSystem.IsAndroid()))
        {
            StartIndeterminateAnimation();
            return;
        }

        if (_isAnimationSubscribed)
        {
            StopIndeterminateAnimation();
        }
    }

    private bool ShouldRunIndeterminateAnimation(bool checkViewport)
        => IsIndeterminate && Primitives.AnimationViewport.CanRender(this, checkViewport);

    private static new void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ProgressBar progressBar)
        {
            progressBar.UpdateIndicator();
            progressBar.InvalidateVisual();
        }
    }

    protected override void OnMinimumChanged(double oldMinimum, double newMinimum)
    {
        base.OnMinimumChanged(oldMinimum, newMinimum);
        UpdateIndicator();
        InvalidateVisual();
    }

    protected override void OnMaximumChanged(double oldMaximum, double newMaximum)
    {
        base.OnMaximumChanged(oldMaximum, newMaximum);
        UpdateIndicator();
        InvalidateVisual();
    }

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);
        UpdateIndicator();
        InvalidateVisual();
    }

    #endregion
}
