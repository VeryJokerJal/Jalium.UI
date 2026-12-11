using Jalium.UI;
using Jalium.UI.Diagnostics;
using Jalium.UI.Input;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

/// <summary>
/// 路由事件测试
/// </summary>
public class RoutedEventTests
{
    [Fact]
    public void RegisterRoutedEvent_ShouldCreateEvent()
    {
        // Arrange & Act
        var routedEvent = EventManager.RegisterRoutedEvent(
            "TestEvent",
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(TestElement));

        // Assert
        Assert.NotNull(routedEvent);
        Assert.Equal("TestEvent", routedEvent.Name);
        Assert.Equal(RoutingStrategy.Bubble, routedEvent.RoutingStrategy);
    }

    [Fact]
    public void BubblingEvent_ShouldBubbleUp()
    {
        // Arrange
        var parent = new TestElement { Name = "Parent" };
        var child = new TestElement { Name = "Child" };
        parent.AddVisualChild(child);

        var handledByParent = false;
        var handledByChild = false;

        parent.AddHandler(TestElement.TestBubblingEvent, new RoutedEventHandler((s, e) =>
        {
            handledByParent = true;
        }));

        child.AddHandler(TestElement.TestBubblingEvent, new RoutedEventHandler((s, e) =>
        {
            handledByChild = true;
        }));

        // Act
        child.RaiseEvent(new RoutedEventArgs(TestElement.TestBubblingEvent, child));

        // Assert
        Assert.True(handledByChild, "Child should handle event first");
        Assert.True(handledByParent, "Parent should receive bubbled event");
    }

    [Fact]
    public void TunnelingEvent_ShouldTunnelDown()
    {
        // Arrange
        var parent = new TestElement { Name = "Parent" };
        var child = new TestElement { Name = "Child" };
        parent.AddVisualChild(child);

        var parentHandledFirst = false;
        var childHandledSecond = false;
        var order = 0;

        parent.AddHandler(TestElement.TestTunnelingEvent, new RoutedEventHandler((s, e) =>
        {
            parentHandledFirst = order == 0;
            order++;
        }));

        child.AddHandler(TestElement.TestTunnelingEvent, new RoutedEventHandler((s, e) =>
        {
            childHandledSecond = order == 1;
            order++;
        }));

        // Act
        child.RaiseEvent(new RoutedEventArgs(TestElement.TestTunnelingEvent, child));

        // Assert
        Assert.True(parentHandledFirst, "Parent should handle tunneling event first");
        Assert.True(childHandledSecond, "Child should handle tunneling event second");
    }

    [Fact]
    public void HandledEvent_ShouldStopBubbling()
    {
        // Arrange
        var parent = new TestElement { Name = "Parent" };
        var child = new TestElement { Name = "Child" };
        parent.AddVisualChild(child);

        var handledByParent = false;

        child.AddHandler(TestElement.TestBubblingEvent, new RoutedEventHandler((s, e) =>
        {
            e.Handled = true;
        }));

        parent.AddHandler(TestElement.TestBubblingEvent, new RoutedEventHandler((s, e) =>
        {
            handledByParent = true;
        }));

        // Act
        child.RaiseEvent(new RoutedEventArgs(TestElement.TestBubblingEvent, child));

        // Assert
        Assert.False(handledByParent, "Parent should not receive handled event");
    }

    [Fact]
    public void DirectEvent_ShouldNotBubbleOrTunnel()
    {
        // Arrange
        var parent = new TestElement { Name = "Parent" };
        var child = new TestElement { Name = "Child" };
        parent.AddVisualChild(child);

        var handledByParent = false;
        var handledByChild = false;

        parent.AddHandler(TestElement.TestDirectEvent, new RoutedEventHandler((s, e) =>
        {
            handledByParent = true;
        }));

        child.AddHandler(TestElement.TestDirectEvent, new RoutedEventHandler((s, e) =>
        {
            handledByChild = true;
        }));

        // Act
        child.RaiseEvent(new RoutedEventArgs(TestElement.TestDirectEvent, child));

        // Assert
        Assert.True(handledByChild, "Child should handle direct event");
        Assert.False(handledByParent, "Parent should not receive direct event");
    }

    [Fact]
    public void InstanceHandlers_KeepTheirDispatchSnapshotWhenRegistrationsChange()
    {
        var element = new TestElement();
        var routedEvent = TestElement.TestDirectEvent;
        var invoked = new List<string>();
        RoutedEventHandler skipped = (_, _) => invoked.Add("ordinary");
        RoutedEventHandler original = (_, _) => invoked.Add("original");
        RoutedEventHandler replacement = (_, _) => invoked.Add("replacement");

        RoutedEventHandler first = (_, args) =>
        {
            invoked.Add("first");
            args.Handled = true;
            element.RemoveHandler(routedEvent, original);
            element.AddHandler(routedEvent, replacement, handledEventsToo: true);
        };
        element.AddHandler(routedEvent, first);
        element.AddHandler(routedEvent, skipped);
        element.AddHandler(routedEvent, original, handledEventsToo: true);

        element.RaiseEvent(new RoutedEventArgs(routedEvent, element));
        Assert.Equal(["first", "original"], invoked);

        invoked.Clear();
        element.RaiseEvent(new RoutedEventArgs(routedEvent, element));
        Assert.Equal(["first", "replacement"], invoked);

        element.RemoveHandler(routedEvent, first);
        element.RemoveHandler(routedEvent, replacement);
        invoked.Clear();
        element.RaiseEvent(new RoutedEventArgs(routedEvent, element));
        Assert.Equal(["ordinary", "replacement"], invoked);
    }

    [Fact]
    public void MouseButtonTranslationFindsHandlersAddedAfterTheFirstRaise()
    {
        var element = new ClassHandlerElement();
        element.RaiseEvent(CreateMouseButtonEvent(UIElement.PreviewMouseDownEvent, MouseButton.Left));
        element.RaiseEvent(CreateMouseButtonEvent(UIElement.MouseUpEvent, MouseButton.Right));

        EventManager.RegisterClassHandler(typeof(ClassHandlerElement), UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(static (sender, args) => ((ClassHandlerElement)sender).ClassArgs = args));
        MouseButtonEventArgs? instanceArgs = null;
        element.MouseRightButtonUp += (_, args) => instanceArgs = args;

        var preview = CreateMouseButtonEvent(UIElement.PreviewMouseDownEvent, MouseButton.Left);
        var release = CreateMouseButtonEvent(UIElement.MouseUpEvent, MouseButton.Right);
        element.RaiseEvent(preview);
        element.RaiseEvent(release);

        Assert.NotNull(element.ClassArgs);
        Assert.NotSame(preview, element.ClassArgs);
        Assert.Same(UIElement.PreviewMouseLeftButtonDownEvent, element.ClassArgs.RoutedEvent);
        Assert.NotNull(instanceArgs);
        Assert.NotSame(release, instanceArgs);
        Assert.Same(UIElement.MouseRightButtonUpEvent, instanceArgs.RoutedEvent);
        Assert.Same(element, instanceArgs.OriginalSource);
    }

    [Fact]
    public void MouseButtonTranslationInvokesAnInheritedOverrideAndPropagatesHandled()
    {
        var parent = new InheritedMouseButtonElement();
        var child = new TestElement();
        parent.AddVisualChild(child);
        var preview = CreateMouseButtonEvent(UIElement.PreviewMouseDownEvent, MouseButton.Left);

        child.RaiseEvent(preview);

        Assert.NotNull(parent.TranslatedArgs);
        Assert.NotSame(preview, parent.TranslatedArgs);
        Assert.Same(child, parent.TranslatedArgs.OriginalSource);
        Assert.True(preview.Handled);
    }

    [Fact]
    public void MouseButtonTranslationRemainsVisibleToRoutedEventDiagnostics()
    {
        var element = new TestElement();
        element.RaiseEvent(CreateMouseButtonEvent(UIElement.PreviewMouseDownEvent, MouseButton.Right));
        var filter = RoutedEventDiagnostics.GetFilter();
        bool wasRecording = RoutedEventDiagnostics.IsRecording;
        try
        {
            RoutedEventDiagnostics.SetFilter([]);
            RoutedEventDiagnostics.StartRecording();
            element.RaiseEvent(CreateMouseButtonEvent(UIElement.PreviewMouseDownEvent, MouseButton.Right));

            Assert.Contains(RoutedEventDiagnostics.Snapshot(), entry =>
                entry.EventName == nameof(UIElement.PreviewMouseRightButtonDown) &&
                entry.OriginalSourceRef is { } reference && reference.TryGetTarget(out var source) &&
                ReferenceEquals(element, source));
        }
        finally
        {
            if (!wasRecording) RoutedEventDiagnostics.StopRecording();
            RoutedEventDiagnostics.SetFilter(filter);
        }
    }

    private static MouseButtonEventArgs CreateMouseButtonEvent(RoutedEvent routedEvent, MouseButton button) =>
        new(routedEvent, new Point(2, 3), button, MouseButtonState.Released, 1,
            MouseButtonState.Released, MouseButtonState.Released, MouseButtonState.Released,
            MouseButtonState.Released, MouseButtonState.Released, ModifierKeys.None, 7);

    private sealed class ClassHandlerElement : TestElement
    {
        internal MouseButtonEventArgs? ClassArgs { get; set; }
    }

    private class MouseButtonOverrideElement : TestElement
    {
        internal MouseButtonEventArgs? TranslatedArgs { get; private set; }

        protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            TranslatedArgs = e;
            e.Handled = true;
        }
    }

    private sealed class InheritedMouseButtonElement : MouseButtonOverrideElement { }

    private class TestElement : FrameworkElement
    {
        public static readonly RoutedEvent TestBubblingEvent =
            EventManager.RegisterRoutedEvent("TestBubbling", RoutingStrategy.Bubble,
                typeof(RoutedEventHandler), typeof(TestElement));

        public static readonly RoutedEvent TestTunnelingEvent =
            EventManager.RegisterRoutedEvent("TestTunneling", RoutingStrategy.Tunnel,
                typeof(RoutedEventHandler), typeof(TestElement));

        public static readonly RoutedEvent TestDirectEvent =
            EventManager.RegisterRoutedEvent("TestDirect", RoutingStrategy.Direct,
                typeof(RoutedEventHandler), typeof(TestElement));

        public new void AddVisualChild(Visual child)
        {
            base.AddVisualChild(child);
        }
    }
}
