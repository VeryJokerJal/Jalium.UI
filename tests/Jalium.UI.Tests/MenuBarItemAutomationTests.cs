using Jalium.UI.Automation;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Automation.Provider;
using Jalium.UI.Controls;
using Jalium.UI.Input;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class MenuBarItemAutomationTests
{
    public MenuBarItemAutomationTests()
    {
        ScrollBarTemplateTestHelper.Register();
        Keyboard.Initialize();
        Keyboard.ClearFocus();
        UIElement.ForceReleaseMouseCapture();
    }

    [Fact]
    public void ExpandAndCollapseUseTheActualOwnerAndAreIdempotent()
    {
        using var scene = new Scene();
        var peer = Assert.IsType<MenuBarItemAutomationPeer>(scene.File.GetAutomationPeer());
        var provider = Assert.IsAssignableFrom<IExpandCollapseProvider>(peer.GetPattern(PatternInterface.ExpandCollapse));
        var transitions = new List<bool>();
        scene.File.PropertyChangedInternal += (property, _, value) =>
        {
            if (property == MenuBarItem.IsMenuOpenProperty) transitions.Add((bool)value!);
        };

        Assert.Equal(ExpandCollapseState.Collapsed, provider.ExpandCollapseState);
        Assert.Equal("File", peer.GetName());
        provider.Expand();
        Assert.True(scene.File.IsMenuOpen);
        Assert.Equal(ExpandCollapseState.Expanded, provider.ExpandCollapseState);
        provider.Expand();
        Assert.True(scene.File.IsMenuOpen);
        Assert.Same(scene.Bar, scene.File.ParentMenuBar);
        Assert.Same(scene.Command, Assert.Single(scene.File.Items));

        provider.Collapse();
        Assert.False(scene.File.IsMenuOpen);
        Assert.Equal(ExpandCollapseState.Collapsed, provider.ExpandCollapseState);
        provider.Collapse();
        Assert.Equal(new[] { true, false }, transitions);
    }

    [Fact]
    public void InvokeTogglesTheHeaderWithoutInvokingItsLeafCommand()
    {
        using var scene = new Scene();
        int commands = 0;
        scene.Command.Command = new RelayCommand(() => commands++);
        var invoke = Assert.IsAssignableFrom<IInvokeProvider>(
            scene.File.GetAutomationPeer()!.GetPattern(PatternInterface.Invoke));

        invoke.Invoke();
        Assert.True(scene.File.IsMenuOpen);
        Assert.Equal(0, commands);
        invoke.Invoke();
        Assert.False(scene.File.IsMenuOpen);
        Assert.Equal(0, commands);
        invoke.Invoke();
        Assert.True(scene.File.IsMenuOpen);
        Assert.Same(scene.Command, Assert.Single(scene.File.Items));
    }

    [Fact]
    public void ExpandingASiblingClosesThePreviousMenuAndLeafInvokeClosesItsRealOwner()
    {
        using var scene = new Scene();
        int commands = 0, clicks = 0;
        scene.SecondCommand.Command = new RelayCommand(() => commands++);
        scene.SecondCommand.Click += (_, _) => clicks++;
        var file = Assert.IsAssignableFrom<IExpandCollapseProvider>(
            scene.File.GetAutomationPeer()!.GetPattern(PatternInterface.ExpandCollapse));
        var edit = Assert.IsAssignableFrom<IExpandCollapseProvider>(
            scene.Edit.GetAutomationPeer()!.GetPattern(PatternInterface.ExpandCollapse));

        file.Expand();
        Assert.True(scene.File.IsMenuOpen);
        edit.Expand();
        Assert.False(scene.File.IsMenuOpen);
        Assert.True(scene.Edit.IsMenuOpen);
        Assert.Equal(ExpandCollapseState.Collapsed, file.ExpandCollapseState);
        Assert.Same(scene.Bar, scene.Edit.ParentMenuBar);
        Assert.Same(scene.SecondCommand, Assert.Single(scene.Edit.Items));

        var leaf = Assert.IsAssignableFrom<IInvokeProvider>(
            scene.SecondCommand.GetAutomationPeer()!.GetPattern(PatternInterface.Invoke));
        leaf.Invoke();
        Dispatcher.GetForCurrentThread().ProcessQueue();

        Assert.Equal(1, commands);
        Assert.Equal(1, clicks);
        Assert.False(scene.Edit.IsMenuOpen);
        Assert.Equal(ExpandCollapseState.Collapsed, edit.ExpandCollapseState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisabledLocalOrInheritedOwnerRejectsEveryActionWithoutSideEffects(bool disableParent)
    {
        using var scene = new Scene();
        int commands = 0;
        scene.Command.Command = new RelayCommand(() => commands++);
        var peer = scene.File.GetAutomationPeer()!;
        var expand = Assert.IsAssignableFrom<IExpandCollapseProvider>(peer.GetPattern(PatternInterface.ExpandCollapse));
        var invoke = Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke));
        expand.Expand();
        Assert.True(scene.File.IsMenuOpen);
        if (disableParent) scene.Bar.IsEnabled = false;
        else scene.File.IsEnabled = false;

        Assert.False(scene.File.IsEnabled);
        Assert.False(scene.File.IsMenuOpen);
        Assert.Throws<InvalidOperationException>(expand.Expand);
        Assert.Throws<InvalidOperationException>(expand.Collapse);
        Assert.Throws<InvalidOperationException>(invoke.Invoke);
        Assert.Equal(0, commands);
        Assert.False(scene.File.IsMenuOpen);
        Assert.Equal(ExpandCollapseState.Collapsed, expand.ExpandCollapseState);
        Assert.Same(scene.Command, Assert.Single(scene.File.Items));
    }

    private sealed class Scene : IDisposable
    {
        internal MenuBar Bar { get; } = new();
        internal MenuBarItem File { get; } = new() { Title = "File" };
        internal MenuBarItem Edit { get; } = new() { Title = "Edit" };
        internal MenuFlyoutItem Command { get; } = new() { Text = "Open" };
        internal MenuFlyoutItem SecondCommand { get; } = new() { Text = "Copy" };
        private readonly Window _window;

        internal Scene()
        {
            File.Items.Add(Command);
            Edit.Items.Add(SecondCommand);
            Bar.Items.Add(File);
            Bar.Items.Add(Edit);
            _window = new Window
            {
                TitleBarStyle = WindowTitleBarStyle.Native,
                Width = 320,
                Height = 120,
                Content = Bar
            };
            _window.Measure(new Size(320, 120));
            _window.Arrange(new Rect(0, 0, 320, 120));
            _window.UpdateLayout();
        }

        public void Dispose()
        {
            try
            {
                File.CloseMenu();
                Edit.CloseMenu();
                Dispatcher.GetForCurrentThread().ProcessQueue();
            }
            finally
            {
                _window.Close();
                Keyboard.ClearFocus();
                UIElement.ForceReleaseMouseCapture();
            }
        }
    }
}
