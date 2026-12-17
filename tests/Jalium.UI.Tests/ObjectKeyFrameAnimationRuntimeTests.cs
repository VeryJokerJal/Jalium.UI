using System.Diagnostics;
using Jalium.UI.Animation;
using Jalium.UI.Controls;
using Jalium.UI.Markup;
using Jalium.UI.Media;
using Jalium.UI.Media.Animation;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class ObjectKeyFrameAnimationRuntimeTests
{
    private static readonly DependencyProperty OptionalNumberProperty = DependencyProperty.RegisterAttached(
        "OptionalNumber", typeof(int?), typeof(ObjectKeyFrameAnimationRuntimeTests),
        new PropertyMetadata(null), value => value is null or int and >= 0);

    [Fact]
    public void VisibilityStoryboard_RepeatsAndRestoresTheBaseValueOnStopAndRestart()
    {
        var target = new TextBlock { Visibility = Visibility.Hidden };
        var animation = new ObjectAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(4),
            RepeatBehavior = RepeatBehavior.Forever
        };
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame(Visibility.Visible, TimeSpan.FromSeconds(1)));
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame(Visibility.Hidden, TimeSpan.FromSeconds(2)));
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame(Visibility.Collapsed, TimeSpan.FromSeconds(3)));
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, new PropertyPath("Visibility"));
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);

        long start = Stopwatch.GetTimestamp();
        try
        {
            AnimationEngineTests.RunInsideFrame(start, _ => storyboard.Begin());
            Assert.Equal(Visibility.Hidden, target.Visibility);
            At(start, 1.25);
            Assert.Equal(Visibility.Visible, target.Visibility);
            At(start, 2.25);
            Assert.Equal(Visibility.Hidden, target.Visibility);
            At(start, 3.25);
            Assert.Equal(Visibility.Collapsed, target.Visibility);
            At(start, 4.25);
            Assert.Equal(Visibility.Hidden, target.Visibility);
            At(start, 5.25);
            Assert.Equal(Visibility.Visible, target.Visibility);
            Assert.Equal(Visibility.Hidden, target.GetAnimationBaseValue(UIElement.VisibilityProperty));

            storyboard.Stop();
            Assert.Equal(Visibility.Hidden, target.Visibility);
            Assert.False(target.HasAnimatedProperties);

            start += 6 * Stopwatch.Frequency;
            AnimationEngineTests.RunInsideFrame(start, _ => storyboard.Begin());
            At(start, 1.25);
            Assert.Equal(Visibility.Visible, target.Visibility);
        }
        finally
        {
            storyboard.Remove();
        }
    }

    [Fact]
    public void MarkupStoryboard_ResolvesNamedTargetAndTypedObjectKeyFrames()
    {
        var storyboard = Assert.IsType<Storyboard>(XamlReader.Parse("""
            <Storyboard xmlns="http://schemas.jalium.ui/2024"
                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        xmlns:ui="clr-namespace:Jalium.UI;assembly=Jalium.UI.Core">
                <ObjectAnimationUsingKeyFrames Storyboard.TargetName="AnimatedText" Storyboard.TargetProperty="Visibility">
                    <DiscreteObjectKeyFrame KeyTime="0:0:0.1" Value="{x:Static ui:Visibility.Collapsed}" />
                </ObjectAnimationUsingKeyFrames>
            </Storyboard>
            """));
        var target = new TextBlock();
        var container = new Border { Child = target };
        NameScope.SetNameScope(container, new NameScope());
        container.RegisterName("AnimatedText", target);

        long start = Stopwatch.GetTimestamp();
        try
        {
            AnimationEngineTests.RunInsideFrame(start, _ => storyboard.Begin(container, isControllable: true));
            At(start, .2);
            Assert.Equal(Visibility.Collapsed, target.Visibility);
        }
        finally
        {
            storyboard.Remove(container);
        }
        Assert.Equal(Visibility.Visible, target.Visibility);
    }

    [Fact]
    public void BeginAnimation_InvalidObjectFramesKeepTheLastValidValueAndPlaybackRecovers()
    {
        var target = new TextBlock { Visibility = Visibility.Hidden };
        var animation = new ObjectAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(2),
            FillBehavior = FillBehavior.Stop
        };
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame(Visibility.Visible, TimeSpan.Zero));
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame("Collapsed", TimeSpan.FromSeconds(.5)));
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame(null!, TimeSpan.FromSeconds(1)));
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame(Visibility.Collapsed, TimeSpan.FromSeconds(1.5)));

        long start = Stopwatch.GetTimestamp();
        try
        {
            AnimationEngineTests.RunInsideFrame(start, _ => target.BeginAnimation(UIElement.VisibilityProperty, animation));
            At(start, .1);
            Assert.Equal(Visibility.Visible, target.Visibility);
            At(start, .75);
            Assert.Equal(Visibility.Visible, target.Visibility);
            At(start, 1.25);
            Assert.Equal(Visibility.Visible, target.Visibility);
            At(start, 1.75);
            Assert.Equal(Visibility.Collapsed, target.Visibility);
            At(start, 2.25);
            Assert.Equal(Visibility.Hidden, target.Visibility);
        }
        finally
        {
            target.BeginAnimation(UIElement.VisibilityProperty, null);
        }
    }

    [Fact]
    public void ApplyAnimationClock_AcceptsObjectKeyFramesOnAnAnimatableProperty()
    {
        var target = new RotateTransform { Angle = 15 };
        var animation = SingleFrame(90.0, .5);
        long start = Stopwatch.GetTimestamp();
        try
        {
            AnimationEngineTests.RunInsideFrame(start, _ => target.ApplyAnimationClock(RotateTransform.AngleProperty, animation.CreateClock()));
            At(start, .75);
            Assert.Equal(90, target.Angle);
        }
        finally
        {
            target.ApplyAnimationClock(RotateTransform.AngleProperty, null);
        }
        Assert.Equal(15, target.Angle);
    }

    [Fact]
    public void Storyboard_ValidatesObjectFramesOnANonVisualTarget()
    {
        var target = new DependencyObject();
        var animation = SingleFrame(5, 0);
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame(-1, TimeSpan.FromSeconds(.5)));
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame(null!, TimeSpan.FromSeconds(1)));
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, new PropertyPath(OptionalNumberProperty));
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);

        long start = Stopwatch.GetTimestamp();
        try
        {
            AnimationEngineTests.RunInsideFrame(start, _ => storyboard.Begin());
            At(start, .25);
            Assert.Equal(5, target.GetValue(OptionalNumberProperty));
            At(start, .75);
            Assert.Equal(5, target.GetValue(OptionalNumberProperty));
            At(start, 1.25);
            Assert.Null(target.GetValue(OptionalNumberProperty));

            target.SetValue(OptionalNumberProperty, 8);
            Assert.Null(target.GetValue(OptionalNumberProperty));
        }
        finally
        {
            storyboard.Remove();
        }
        Assert.Equal(8, target.GetValue(OptionalNumberProperty));
    }

    [Fact]
    public void BeginAnimation_PreservesANullSnapshotUntilTheFirstKeyFrame()
    {
        var target = new ContentControl { Content = "base" };
        var property = ContentControl.ContentProperty;
        var next = SingleFrame("next", .5);
        next.KeyFrames.Add(new DiscreteObjectKeyFrame(DependencyProperty.UnsetValue, TimeSpan.FromSeconds(1)));
        long start = Stopwatch.GetTimestamp();
        try
        {
            AnimationEngineTests.RunInsideFrame(start, _ => target.BeginAnimation(property, SingleFrame(null, 0)));
            At(start, .1);
            Assert.Null(target.Content);

            AnimationEngineTests.RunInsideFrame(start + Stopwatch.Frequency / 4,
                _ => target.BeginAnimation(property, next));
            Assert.Null(target.Content);
            At(start, 1);
            Assert.Equal("next", target.Content);
            At(start, 1.5);
            Assert.Equal("next", target.Content);
        }
        finally
        {
            target.BeginAnimation(property, null);
        }
        Assert.Equal("base", target.Content);
    }

    private static ObjectAnimationUsingKeyFrames SingleFrame(object? value, double seconds)
    {
        var animation = new ObjectAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(2) };
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame(value!, TimeSpan.FromSeconds(seconds)));
        return animation;
    }

    private static void At(long start, double seconds) =>
        AnimationManager.ProcessFrame(start + (long)(seconds * Stopwatch.Frequency));
}
