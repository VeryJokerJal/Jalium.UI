using System.Reflection;
using System.Runtime.CompilerServices;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Markup;
using Jalium.UI.Media;
using Jalium.UI.Media.Animation;
using Jalium.UI.Media.Effects;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class MutableBrushOwnerInvalidationTests
{
    private static readonly FieldInfo s_isRenderDirtyField =
        typeof(Visual).GetField("_isRenderDirty", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Visual._isRenderDirty field not found.");

    [Fact]
    public void SolidColorMutation_InvalidatesOnlyVisualOwners()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x10, 0x20, 0x30));
        var owner = new Border { Background = brush };
        var unrelated = new Border();
        _ = owner.Background;
        ClearRenderDirty(owner, unrelated);

        brush.Color = Color.FromRgb(0x40, 0x50, 0x60);

        Assert.True(IsRenderDirty(owner));
        Assert.False(IsRenderDirty(unrelated));
    }

    [Fact]
    public void SharedBrushMutation_InvalidatesEveryOwner()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x10, 0x20, 0x30));
        var first = new Border { Background = brush };
        var second = new Border { BorderBrush = brush };
        _ = first.Background;
        _ = second.BorderBrush;
        ClearRenderDirty(first, second);

        brush.Color = Color.FromRgb(0x40, 0x50, 0x60);

        Assert.True(IsRenderDirty(first));
        Assert.True(IsRenderDirty(second));
    }

    [Fact]
    public void ReplacingBrush_RemovesOnlyThatPropertyUse()
    {
        var shared = new SolidColorBrush(Color.FromRgb(0x10, 0x20, 0x30));
        var replacement = new SolidColorBrush(Color.FromRgb(0x70, 0x80, 0x90));
        var owner = new Border
        {
            Background = shared,
            BorderBrush = shared
        };
        _ = owner.Background;
        _ = owner.BorderBrush;

        owner.Background = replacement;
        _ = owner.Background;
        ClearRenderDirty(owner);
        shared.Color = Color.FromRgb(0x40, 0x50, 0x60);
        Assert.True(IsRenderDirty(owner));

        owner.BorderBrush = replacement;
        _ = owner.BorderBrush;
        ClearRenderDirty(owner);
        shared.Color = Color.FromRgb(0xA0, 0xB0, 0xC0);
        Assert.False(IsRenderDirty(owner));

        replacement.Color = Color.FromRgb(0x01, 0x02, 0x03);
        Assert.True(IsRenderDirty(owner));
    }

    [Fact]
    public void GradientStopMutation_InvalidatesGradientOwner()
    {
        var gradient = new LinearGradientBrush(
            Color.FromRgb(0x10, 0x20, 0x30),
            Color.FromRgb(0x40, 0x50, 0x60),
            new Point(0, 0),
            new Point(1, 1));
        var owner = new Border { Background = gradient };
        _ = owner.Background;
        ClearRenderDirty(owner);

        gradient.GradientStops[0].Color = Color.FromRgb(0x70, 0x80, 0x90);

        Assert.True(IsRenderDirty(owner));
    }

    [Fact]
    public void BrushStoredInNonBrushProperty_DoesNotBecomeRenderOwner()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x10, 0x20, 0x30));
        var element = new Border { Tag = brush };
        _ = element.Tag;
        ClearRenderDirty(element);

        brush.Color = Color.FromRgb(0x40, 0x50, 0x60);

        Assert.False(IsRenderDirty(element));
    }

    [Fact]
    public void ReadingInheritedBrush_RegistersTheDrawingChildAsOwner()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x10, 0x20, 0x30));
        var parent = new VisualHostControl { Foreground = brush };
        var child = new TextBlock { Text = "Inherited foreground" };
        parent.Attach(child);

        Assert.Same(brush, child.Foreground);
        ClearRenderDirty(parent, child);

        brush.Color = Color.FromRgb(0x40, 0x50, 0x60);

        Assert.True(IsRenderDirty(child));
    }

    [Fact]
    public void SharedBrushOwnerRegistration_DoesNotKeepElementAlive()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x10, 0x20, 0x30));
        WeakReference ownerReference = CreateWeakOwner(brush);

        CollectOwner();

        Assert.False(ownerReference.IsAlive);

        // Also exercises dead-registration pruning; a collected owner must neither throw nor
        // leave a permanent tombstone when the shared brush changes later.
        brush.Color = Color.FromRgb(0x40, 0x50, 0x60);
        GC.KeepAlive(brush);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedEffects_OnlyInvalidateLiveCurrentOwners(bool backdrop)
    {
        var shadow = backdrop ? null : new DropShadowEffect();
        var blur = backdrop ? new BackdropBlurEffect() : null;
        var first = new Border { Effect = shadow, BackdropEffect = blur };
        var second = new Border { Effect = shadow, BackdropEffect = blur };
        var detached = CreateWeakEffectOwner(shadow, blur);
        CollectOwner();
        Assert.False(detached.IsAlive);

        ClearRenderDirty(first, second);
        if (backdrop) blur!.BlurRadius = 37;
        else shadow!.BlurRadius = 37;
        Assert.True(IsRenderDirty(first));
        Assert.True(IsRenderDirty(second));

        if (backdrop) first.BackdropEffect = new BackdropBlurEffect();
        else first.Effect = new DropShadowEffect();
        ClearRenderDirty(first, second);
        if (backdrop) blur!.BlurRadius = 38;
        else shadow!.BlurRadius = 38;
        Assert.False(IsRenderDirty(first));
        Assert.True(IsRenderDirty(second));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateWeakEffectOwner(DropShadowEffect? shadow, BackdropBlurEffect? blur) =>
        new(new Border { Effect = shadow, BackdropEffect = blur });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedTransform_DoesNotKeepDetachedPagesAlive(bool layout)
    {
        var transform = new TransformGroup(new TranslateTransform(4, 7));
        var pages = new WeakReference[12];
        for (var i = 0; i < pages.Length; i++)
            pages[i] = CreateWeakTransformPage(transform, layout);

        CollectOwner();
        Assert.All(pages, page => Assert.False(page.IsAlive));

        // Reusing the same cached group after its first owner was collected
        // must still invalidate new owners on a nested transform change.
        var next = new Border();
        if (layout) next.LayoutTransform = transform;
        else next.RenderTransform = transform;
        next.Measure(new Size(50, 50));
        next.ClearRenderDirty();
        ((TranslateTransform)transform.Children[0]).X++;
        if (layout) Assert.False(next.IsMeasureValid);
        else Assert.True(next.IsSubtreeCompositionDirty);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateWeakTransformPage(Transform transform, bool layout)
    {
        var child = new Border();
        if (layout) child.LayoutTransform = transform;
        else child.RenderTransform = transform;
        return new WeakReference(new Grid { Children = { child } });
    }

    [Fact]
    public void SharedTransform_TracksRenderAndLayoutOwnersIndependentlyAfterCollection()
    {
        var scale = new ScaleTransform(1, 1);
        var shared = new TransformGroup(scale);
        var render = new Border { RenderTransform = shared };
        var layout = new Border { LayoutTransform = shared, RenderTransform = shared };
        var size = new Size(50, 50);
        render.Measure(size);
        layout.Measure(size);
        render.ClearRenderDirty();
        layout.ClearRenderDirty();
        CollectOwner();
        scale.ScaleX = 2;
        Assert.True(render.IsSubtreeCompositionDirty);
        Assert.True(render.IsMeasureValid);
        Assert.False(layout.IsMeasureValid);

        render.RenderTransform = new TranslateTransform();
        layout.LayoutTransform = null;
        render.Measure(size);
        layout.Measure(size);
        render.ClearRenderDirty();
        layout.ClearRenderDirty();
        scale.ScaleX = 3;
        Assert.False(render.IsSubtreeCompositionDirty);
        Assert.True(layout.IsMeasureValid);
        Assert.True(layout.IsSubtreeCompositionDirty);
    }

    [Fact]
    public void SharedThemeBrushDoesNotRootCompletedTransitions()
    {
        var shared = new SolidColorBrush(Color.Red);
        var transitions = new WeakReference[64];
        for (int i = 0; i < transitions.Length; i++)
            transitions[i] = CreateTransitionReference(shared);

        CollectOwner();

        Assert.All(transitions, weak => Assert.False(weak.IsAlive));
        shared.Color = Color.Blue;
        GC.KeepAlive(shared);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateTransitionReference(Brush shared)
    {
        var transition = AnimationFactory.CreateTransitionAnimation(
            typeof(Brush), null, shared, TimeSpan.FromMilliseconds(150),
            TransitionTimingFunction.Recommended);
        return new WeakReference(Assert.IsType<BrushAnimation>(transition));
    }

    [Fact]
    public void BrushAnimationTracksEndpointChangesUntilTheLastUseIsRemoved()
    {
        var shared = new SolidColorBrush(Color.Red);
        var other = new SolidColorBrush(Color.Blue);
        var visual = new Border { Background = shared };
        _ = visual.Background;
        var animation = new BrushAnimation { From = shared, To = shared };
        int changes = 0;
        animation.Changed += (_, _) => changes++;

        animation.From = other;
        changes = 0;
        ClearRenderDirty(visual);
        shared.Opacity = 0.5;
        Assert.Equal(1, changes);
        Assert.True(IsRenderDirty(visual));
        animation.To = null;
        changes = 0;
        shared.Color = Color.White;
        Assert.Equal(0, changes);
        other.Color = Color.Black;
        Assert.Equal(1, changes);
        GC.KeepAlive(animation);
    }

    [Fact]
    public void SingleOwner_UsesCompactWeakSlot_AndPromotesOnlyWhenShared()
    {
        var singleOwnerField = typeof(Brush).GetField(
            "_singleRenderOwner",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sharedOwnersField = typeof(Brush).GetField(
            "_renderOwners",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var brush = new SolidColorBrush(Color.FromRgb(0x10, 0x20, 0x30));
        var first = new Border { Background = brush };
        _ = first.Background;

        Assert.NotNull(singleOwnerField.GetValue(brush));
        Assert.Null(sharedOwnersField.GetValue(brush));

        var second = new Border { Background = brush };
        _ = second.Background;

        Assert.Null(singleOwnerField.GetValue(brush));
        Assert.NotNull(sharedOwnersField.GetValue(brush));
    }

    [Fact]
    public void ThemeSwitch_DoesNotDirtyVisualWithoutThemeBrushDependencies()
    {
        ResetApplicationState();
        ThemeLoader.Initialize();
        var application = new Application();

        try
        {
            var probe = new RenderProbe();
            var root = new StackPanel();
            root.Children.Add(probe);
            application.MainWindow = new Window { Content = root };
            ClearRenderDirty(probe);

            ThemeVariant target = ThemeManager.CurrentTheme == ThemeVariant.Dark
                ? ThemeVariant.Light
                : ThemeVariant.Dark;
            ThemeManager.ApplyTheme(target);

            Assert.False(IsRenderDirty(probe));
        }
        finally
        {
            ResetApplicationState();
        }
    }

    private static bool IsRenderDirty(Visual visual) => (bool)s_isRenderDirtyField.GetValue(visual)!;

    private static void ClearRenderDirty(params Visual[] visuals)
    {
        foreach (Visual visual in visuals)
        {
            s_isRenderDirtyField.SetValue(visual, false);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateWeakOwner(Brush brush)
    {
        var owner = new Border { Background = brush };
        _ = owner.Background;
        return new WeakReference(owner);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CollectOwner()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static void ResetApplicationState()
    {
        typeof(Application)
            .GetField("_current", BindingFlags.NonPublic | BindingFlags.Static)?
            .SetValue(null, null);
        typeof(ThemeManager)
            .GetMethod("Reset", BindingFlags.NonPublic | BindingFlags.Static)?
            .Invoke(null, null);
    }

    private sealed class VisualHostControl : Control
    {
        public void Attach(UIElement child) => AddVisualChild(child);
    }

    private sealed class RenderProbe : FrameworkElement
    {
    }
}
