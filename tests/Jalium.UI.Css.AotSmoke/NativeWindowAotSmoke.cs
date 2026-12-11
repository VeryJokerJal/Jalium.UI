using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Diagnostics;
using Jalium.UI;
using Jalium.UI.Automation.Provider;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Navigation;
using static ControlAotSmoke;

internal static class NativeWindowAotSmoke
{
    internal static void Run()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This smoke requires the Windows native platform libraries.");

        // Native window/clipboard services require the UI thread to be STA.
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                VerifyWindows();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void VerifyWindows()
    {
        var label = new TextBlock { Text = "Native AOT window" };
        var window = new Window
        {
            Content = label,
            Title = "Native AOT smoke",
            Width = 320,
            Height = 160,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        try
        {
            window.UpdateDefaultStyle();
            window.ApplyTemplate();
            Layout(window);
            Check(window.Background != null && label.ActualWidth > 0,
                "Window lost its theme or content layout");
            // A real platform window, immediately hidden and closed. No modal loop
            // or interactive user input is required.
            window.Show();
            Check(window.Handle != 0 && IsWindowVisible(window.Handle), "Window did not show its native host");
            RequirePresentedFrame(window);
            AotTypeRegistry.Register<NativePropertyModel>();
            var model = new NativePropertyModel();
            var propertyGrid = new PropertyGrid { SelectedObject = model };
            window.Width = 560;
            window.Height = 360;
            window.Content = propertyGrid;
            window.UpdateLayout();
            RequirePresentedFrame(window);
            var row = Descendants<PropertyGridRow>(propertyGrid).Single(r => r.Property?.Name == nameof(NativePropertyModel.Value));
            var editor = (PropertyGridEditor)row.FindName("PART_Editor")!;
            var input = (TextBox)editor.FindName("PART_TextBox")!;
            Check(input.Text == "Native value" && editor.BeginEdit(), "Native hosted PropertyGrid did not display its bound value");
            input.SetCurrentValue(TextBox.TextProperty, "Edited in native window");
            Check(editor.CommitEdit() && model.Value == "Edited in native window", "Native hosted PropertyGrid did not commit its edit");
            RequirePresentedFrame(window);
            VerifyNativeChrome(window);
            window.Hide();
            ((TitleBarButton)window.TitleBar!.FindName("PART_CloseButton")!).PerformClick();
            Check(window.Handle == 0, "Native TitleBar close button did not close its actual window");
        }
        finally { window.Close(); }
        Console.WriteLine("NATIVE WINDOW PASS Window theme, PropertyGrid binding/editing, TitleBar/TitleBarButton/WindowCommandBar native rendering and actions, successful native presents, show/hide/close");

        var navigation = new NavigationWindow { Width = 480, Height = 280, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            navigation.UpdateDefaultStyle();
            navigation.ApplyTemplate();
            Layout(navigation);
            Check(navigation.FindName("PART_ContentPresenter") is ContentPresenter &&
                  navigation.FindName("PART_BackButton") is Button { Command: not null },
                "NavigationWindow template or navigation command missing");
            navigation.Show();
            Check(navigation.Handle != 0 && IsWindowVisible(navigation.Handle), "NavigationWindow did not show its native host");
            RequirePresentedFrame(navigation);
            var first = new TextBlock { Text = "First" };
            var second = new TextBlock { Text = "Second" };
            Check(navigation.Navigate(first), "NavigationWindow did not accept its first page");
            RequirePresentedFrame(navigation);
            Check(first.IsVisible && first.RenderSize.Width > 0 && first.RenderSize.Height > 0,
                "NavigationWindow first page was not laid out in its native host");
            Check(navigation.Navigate(second) && navigation.CanGoBack,
                "NavigationWindow did not record its journal");
            RequirePresentedFrame(navigation);
            ((Button)navigation.FindName("PART_BackButton")!).PerformClick();
            Check(ReferenceEquals(navigation.Content, first), "NavigationWindow back command failed");
            RequirePresentedFrame(navigation);
        }
        finally { navigation.Close(); }
        Console.WriteLine("NATIVE WINDOW PASS NavigationWindow actual show, successful native presents for pages and Back-button journal navigation");

        var settings = new FontDialog { FontSize = 12 };
        var font = new FontDialogWindow(settings) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            font.UpdateDefaultStyle();
            font.ApplyTemplate();
            Layout(font);
            Check(font.FindName("PART_FontDialogRoot") is ScrollViewer &&
                  font.FindName("PART_AcceptButton") is Button,
                "FontDialogWindow template is incomplete");
            font.Show();
            Check(font.Handle != 0 && IsWindowVisible(font.Handle), "FontDialogWindow did not show its native host");
            RequirePresentedFrame(font);
            var fontSizeInput = (TextBox)font.FindName("PART_FontSize")!;
            fontSizeInput.SetCurrentValue(TextBox.TextProperty, "18");
            Check(font.FontSizeText == "18", "FontDialogWindow font-size input did not update its binding");
            Check(font.SelectedFontSize == 18, "FontDialogWindow did not update font selection");
            RequirePresentedFrame(font);
            ((Button)font.FindName("PART_AcceptButton")!).PerformClick();
            Check(settings.FontSize == 18, "FontDialogWindow did not commit the selection");
            Check(font.DialogResult == true && font.Handle == 0, "FontDialogWindow accept did not close its actual native host");
        }
        finally { font.Close(); }
        Console.WriteLine("NATIVE WINDOW PASS FontDialogWindow actual show/presents, bound font-size editing, accept and native close");

        var message = new MessageBoxDialog("Native AOT message", "Test", MessageBoxButton.YesNo,
            MessageBoxImage.Information, MessageBoxResult.No) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            Layout(message);
            Check(Descendants<TextBlock>(message).Any(text => text.Text == "Native AOT message"),
                "MessageBoxDialog lost the message binding");
            var yes = message.FindName("PART_YesButton") as Button;
            Check(yes is { Visibility: Visibility.Visible }, "MessageBoxDialog lost its response state");
            message.Show();
            Check(message.Handle != 0 && IsWindowVisible(message.Handle), "MessageBoxDialog did not show its native host");
            RequirePresentedFrame(message);
            message.MessageText = "Updated Native AOT message";
            RequirePresentedFrame(message);
            Check(Descendants<TextBlock>(message).Any(text => text.Text == message.MessageText),
                "MessageBoxDialog did not show its updated message binding");
            yes!.PerformClick();
            Check(message.Result == MessageBoxResult.Yes, "MessageBoxDialog response failed");
            Check(message.DialogResult == true && message.Handle == 0, "MessageBoxDialog Yes did not close its actual native host");
        }
        finally
        {
            // An unselected Yes/No dialog deliberately vetoes Close.
            message.Buttons = MessageBoxButton.OK;
            message.Close();
        }
        Console.WriteLine("NATIVE WINDOW PASS MessageBoxDialog actual show/presents, live message update, Yes response and native close");
        Console.WriteLine("Native window AOT smoke passed (4/4)");
    }

    private static void VerifyNativeChrome(Window window)
    {
        var title = window.TitleBar ?? throw new InvalidOperationException("Native custom-chrome Window has no TitleBar");
        Check(title.GetType() == typeof(TitleBar) && title.TemplateRootInternal != null,
            "Native Window did not create the exact authored TitleBar type/template");
        int leftCount = 0, rightCount = 0;
        var left = new Button { Content = "Save", Command = new RelayCommand(() => leftCount++) };
        var right = new Button { Content = "More", Command = new RelayCommand(() => rightCount++) };
        var commands = new WindowCommandBar
        {
            LeftCommands = left, RightCommands = right, Title = "Actions", IsTitleVisible = true,
            Width = 280, Height = 32
        };
        window.Width = 700;
        window.LeftWindowCommands = commands;
        window.Title = "Updated native AOT title";
        window.UpdateLayout();
        RequirePresentedFrame(window);
        Check(title.Title == window.Title && Descendants<TextBlock>(title).Any(label => label.Text == window.Title),
            "Native Window title change did not reach its visible TitleBar");
        Check(ReferenceEquals(title.LeftWindowCommands, commands) && commands.TemplateRootInternal != null &&
            Descendants<TextBlock>(commands).Any(label => label.Text == "Actions"),
            "Native Window did not present its WindowCommandBar content");
        left.PerformClick();
        right.PerformClick();
        Check(leftCount == 1 && rightCount == 1, "Native hosted WindowCommandBar did not execute its actual buttons");
        VerifyNativeFlyout(window, left);
        VerifyNativeMenu(window, right);
        Console.WriteLine("NATIVE POPUP PASS Flyout overlay and MenuFlyout external HWND successful presents, actual text readback, action/close and disposal");
        RequireNativeTextPixels(window, Descendants<TextBlock>(commands).Single(label => label.Text == "Actions"));
        var maximize = (TitleBarButton)title.FindName("PART_MaximizeButton")!;
        var minimize = (TitleBarButton)title.FindName("PART_MinimizeButton")!;
        var close = (TitleBarButton)title.FindName("PART_CloseButton")!;
        Check(maximize.GetType() == typeof(TitleBarButton) && minimize.GetType() == typeof(TitleBarButton) &&
            close.GetType() == typeof(TitleBarButton), "Native TitleBar did not generate the exact caption-button type");
        maximize.PerformClick();
        Check(window.WindowState == WindowState.Maximized && title.IsMaximized && maximize.Kind == TitleBarButtonKind.Restore,
            "Native TitleBar maximize did not update its host and restore affordance");
        RequirePresentedFrame(window);
        maximize.PerformClick();
        Check(window.WindowState == WindowState.Normal && !title.IsMaximized && maximize.Kind == TitleBarButtonKind.Maximize,
            "Native TitleBar restore did not return the window to normal");
        minimize.PerformClick();
        Check(window.WindowState == WindowState.Minimized, "Native TitleBar minimize did not minimize its actual window");
        window.WindowState = WindowState.Normal;
        RequirePresentedFrame(window);
        int canceledCloses = 0;
        EventHandler<System.ComponentModel.CancelEventArgs> cancel = (_, args) => { canceledCloses++; args.Cancel = true; };
        window.Closing += cancel;
        try
        {
            close.PerformClick();
            Check(canceledCloses == 1 && window.Handle != 0, "Native TitleBar close did not honor the host's Closing cancellation");
        }
        finally
        {
            window.Closing -= cancel;
        }
        RequirePresentedFrame(window);
    }

    private static void VerifyNativeFlyout(Window window, FrameworkElement target)
    {
        var presenter = new FlyoutPresenter { Width = 220 };
        var flyout = new NativeFlyout(presenter);
        int actions = 0, opened = 0, closed = 0;
        var accept = new Button
        {
            Content = "Accept flyout",
            Command = new RelayCommand(() => { actions++; flyout.Hide(); })
        };
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = "Native hosted flyout" });
        content.Children.Add(accept);
        presenter.Content = content;
        flyout.Opened += (_, _) => opened++;
        flyout.Closed += (_, _) => closed++;
        try
        {
            flyout.ShowAt(target);
            window.UpdateLayout();
            RequirePresentedFrame(window);
            Check(flyout.IsOpen && presenter.IsOpen && opened == 1 && presenter.IsVisible &&
                presenter.RenderSize.Width > 0 && presenter.RenderSize.Height > 0 &&
                ReferenceEquals(Window.GetWindow(presenter), window),
                "Flyout did not acquire a visible popup host in its actual native owner");
            Check(Descendants<TextBlock>(presenter).Any(label => label.Text == "Native hosted flyout"),
                "Native popup host did not display the flyout's actual content");
            RequireNativeTextPixels(window, Descendants<TextBlock>(presenter).Single(label => label.Text == "Native hosted flyout"));
            accept.PerformClick();
            Check(actions == 1 && closed == 1 && !flyout.IsOpen && !presenter.IsOpen,
                "Native flyout action did not execute once and close its popup host");
            RequirePresentedFrame(window);
        }
        finally
        {
            flyout.Hide();
        }
    }

    private static void VerifyNativeMenu(Window window, FrameworkElement target)
    {
        int invoked = 0;
        var item = new MenuFlyoutItem { Text = "Native menu action", Command = new RelayCommand(() => invoked++) };
        var flyout = new MenuFlyout();
        flyout.Items.Add(item);
        try
        {
            flyout.ShowAt(target);
            window.Dispatcher.ProcessQueue();
            var popup = Ancestor<PopupWindow>(item)
                ?? throw new InvalidOperationException("MenuFlyout did not create its actual external native popup host");
            Console.WriteLine($"NATIVE MENU INITIAL {MenuState(flyout, popup, item, window)}");
            // Show creates the HWND and measures the child synchronously, but
            // the external host arranges it in its scheduled render pass.
            // One dispatcher cohort need not include that reentrant pass.
            RequirePresentedFrame(popup);
            Check(flyout.IsOpen && popup.Handle != 0 && IsWindowVisible(popup.Handle) &&
                ReferenceEquals(popup.OwnerWindow, window) && item.IsVisible &&
                item.RenderSize.Width > 0 && item.RenderSize.Height > 0,
                $"MenuFlyout's external HWND or original menu item is not visible with valid layout: {MenuState(flyout, popup, item, window)}");
            var presenter = Ancestor<MenuFlyoutPresenter>(item);
            Check(presenter is { TemplateRootInternal: not null }, "External menu lost its authored MenuFlyoutPresenter");
            var text = (TextBlock)item.FindName("PART_Text")!;
            Check(text.Text == item.Text, "External menu's authored text part lost its original item's content");
            RequireNativeTextPixels(popup, text);
            ((IInvokeProvider)item.GetAutomationPeer()!).Invoke();
            Check(invoked == 1 && !flyout.IsOpen && popup.Handle == 0,
                "Native MenuFlyout invocation did not run its command and dispose the external popup host");
        }
        finally
        {
            flyout.Hide();
        }
    }

    private static string MenuState(MenuFlyout flyout, PopupWindow popup, MenuFlyoutItem item, Window owner) =>
        $"open={flyout.IsOpen}, hwnd=0x{popup.Handle:X}, hwndVisible={popup.Handle != 0 && IsWindowVisible(popup.Handle)}, " +
        $"correctOwner={ReferenceEquals(popup.OwnerWindow, owner)}, itemVisible={item.IsVisible}, visibility={item.Visibility}, " +
        $"renderSize={item.RenderSize}, desiredSize={item.DesiredSize}, presents={popup.SuccessfulPresentCount}, backend={popup.RenderTarget?.Backend}";

    private static void RequireNativeTextPixels(Window window, TextBlock text)
    {
        var target = window.RenderTarget ?? throw new InvalidOperationException("Native Window has no live render target");
        Check(target.RequestReadback() == JaliumResult.Ok, $"Window {target.Backend} target rejected readback");
        RequirePresentedFrame(window);
        Check(ReferenceEquals(target, window.RenderTarget), "Window replaced its render target during text readback");
        RequireTextContrast(target, text, window, window.DpiScale);
    }

    private static void RequireNativeTextPixels(PopupWindow popup, TextBlock text)
    {
        var target = popup.RenderTarget ?? throw new InvalidOperationException("External popup has no live render target");
        Check(target.RequestReadback() == JaliumResult.Ok, $"Popup {target.Backend} target rejected readback");
        RequirePresentedFrame(popup);
        Check(ReferenceEquals(target, popup.RenderTarget), "External popup replaced its render target during text readback");
        RequireTextContrast(target, text, popup, popup.OwnerWindow.DpiScale);
    }

    private static void RequirePresentedFrame(PopupWindow popup)
    {
        var before = popup.SuccessfulPresentCount;
        popup.InvalidateWindow();
        var timer = Stopwatch.StartNew();
        while (popup.SuccessfulPresentCount <= before && timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            popup.OwnerWindow.Dispatcher.ProcessQueue();
            Thread.Yield();
        }
        Check(popup.SuccessfulPresentCount > before,
            $"External popup did not present its requested frame (hwnd=0x{popup.Handle:X}, backend={popup.RenderTarget?.Backend}, before={before}, after={popup.SuccessfulPresentCount})");
    }

    private static void RequireTextContrast(RenderTarget target, TextBlock text, Visual root, double dpiScale)
    {
        Check(text.IsVisible && text.RenderSize.Width > 0 && text.RenderSize.Height > 0,
            $"Native text '{text.Text}' has no visible layout");
        var width = target.Width;
        var height = target.Height;
        var pixels = new byte[checked(width * height * 4)];
        Check(target.FetchReadback(pixels, checked((uint)width * 4), out var capturedWidth, out var capturedHeight) == JaliumResult.Ok &&
            capturedWidth == width && capturedHeight == height,
            $"Native {target.Backend} HWND readback is incomplete");
        var transform = text.TransformToVisual(root)
            ?? throw new InvalidOperationException($"Native text '{text.Text}' has no transform into its HWND root");
        var bounds = transform.TransformBounds(new Rect(text.RenderSize));
        var left = Math.Clamp((int)Math.Floor(bounds.Left * dpiScale), 0, width);
        var top = Math.Clamp((int)Math.Floor(bounds.Top * dpiScale), 0, height);
        var right = Math.Clamp((int)Math.Ceiling(bounds.Right * dpiScale), 0, width);
        var bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom * dpiScale), 0, height);
        Check(right > left && bottom > top, $"Native text '{text.Text}' lies outside its presented surface: {bounds}");
        int minimum = 255, maximum = 0, visible = 0;
        for (int y = top; y < bottom; y++)
        for (int x = left; x < right; x++)
        {
            var index = (y * width + x) * 4;
            if (pixels[index + 3] == 0) continue;
            int luminance = (pixels[index] + pixels[index + 1] + pixels[index + 2]) / 3;
            minimum = Math.Min(minimum, luminance);
            maximum = Math.Max(maximum, luminance);
            visible++;
        }
        // This crop belongs only to the authored TextBlock; the window and menu
        // borders cannot satisfy the check by painting their backgrounds.
        Check(visible > 4 && maximum - minimum > 32,
            $"Native text '{text.Text}' produced no contrasting glyph pixels in its own HWND region (bounds={bounds}, crop={left},{top},{right},{bottom}, visible={visible}, range={minimum}..{maximum}, backend={target.Backend})");
    }

    private static T? Ancestor<T>(Visual element) where T : Visual
    {
        for (var parent = element.VisualParent; parent != null; parent = parent.VisualParent)
            if (parent is T value) return value;
        return null;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    private static void RequirePresentedFrame(Window window)
    {
        var before = window.SuccessfulPresentCount;
        window.ForceRenderFrame();
        var timer = Stopwatch.StartNew();
        while (window.SuccessfulPresentCount <= before && timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            window.Dispatcher.ProcessQueue();
            Thread.Sleep(1);
        }
        Check(window.SuccessfulPresentCount > before,
            $"Native window did not present an updated frame (backend={window.RenderTarget?.Backend}, before={before}, after={window.SuccessfulPresentCount})");
    }

    private sealed class NativePropertyModel
    {
        public string Value { get; set; } = "Native value";
    }

    private sealed class NativeFlyout(FlyoutPresenter presenter) : FlyoutBase
    {
        protected override Control CreatePresenter() => presenter;
    }
}
