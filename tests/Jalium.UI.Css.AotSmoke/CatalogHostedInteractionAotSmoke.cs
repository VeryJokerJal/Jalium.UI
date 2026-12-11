using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using static ControlAotSmoke;

internal static class CatalogHostedInteractionAotSmoke
{
    internal static bool TryRun(FrameworkElement element, FrameworkElement host,
        out CatalogControlInteractionAotSmoke.Coverage coverage)
    {
        string description;
        switch (element)
        {
            case ContentDialog dialog:
                Dialog(dialog, host);
                description = "real in-place Window owner, primary command/result, close result and native dialog content";
                break;
            case FlyoutPresenter presenter:
                Flyout(presenter, host);
                description = "FlyoutBase-owned presenter open, action command, close and native content";
                break;
            case InfoBar bar:
                Info(bar, host);
                description = "message/severity update, action command, close event and reopen";
                break;
            case ToastNotificationHost toasts:
                Toast(toasts, null, host);
                description = "in-app toast creation, typed message/action, close removal and visible replacement";
                break;
            case ToastNotificationItem toast:
                Toast(new ToastNotificationHost(), toast, host);
                description = "original item in a real in-app toast host, action/close/removal and reopen";
                break;
            case ToolTip tip:
                Tooltip(tip, host);
                description = "content update, placement target, open/close lifecycle and native tip content";
                break;
            case SplashScreenPresenter splash:
                Splash(splash, host);
                description = "typed drawing image source replacement, empty/recovery states and changed native pixels";
                break;
            case TitleBar title:
                Title(title, host);
                description = "caption/command content, generated minimize/maximize/close buttons and restore glyph; native Window actions also covered separately";
                break;
            case TitleBarButton button:
                TitleButton(button, host);
                description = "caption glyph kind change and button command; real native Window actions also covered separately";
                break;
            case WindowCommandBar commands:
                Commands(commands, host);
                description = "caption visibility/update and left/right command interaction; native Window presentation also covered separately";
                break;
            default:
                coverage = default;
                return false;
        }
        coverage = new(true, true, true, description);
        return true;
    }

    private static void Dialog(ContentDialog dialog, FrameworkElement host)
    {
        var app = Application.Current ?? throw new InvalidOperationException("ContentDialog catalog needs the current application");
        var previousShutdownMode = app.ShutdownMode;
        var previousMainWindow = app.MainWindow;
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var owner = new Window { Width = 600, Height = 450, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            dialog.Title = "Catalog confirmation";
            dialog.Content = new TextBlock { Text = "Keep the edited document?" };
            dialog.PrimaryButtonText = "Keep";
            dialog.CloseButtonText = "Cancel";
            int commands = 0;
            dialog.PrimaryButtonCommand = new RelayCommand(() => commands++);
            owner.Content = host;
            Layout(owner);
            var primaryResult = dialog.ShowAsync(ContentDialogPlacement.InPlace);
            Layout(owner);
            Check(ContainsText(dialog, "Catalog confirmation") && ContainsText(dialog, "Keep the edited document?"),
                "ContentDialog did not render its title/content in its real owner");
            RequireInk(dialog);
            ((ButtonBase)dialog.FindName("PART_PrimaryButton")!).PerformClick();
            Check(primaryResult.IsCompletedSuccessfully && primaryResult.Result == ContentDialogResult.Primary && commands == 1,
                "ContentDialog primary button did not execute once and complete its actual result");
            var closeResult = dialog.ShowAsync(ContentDialogPlacement.InPlace);
            Layout(owner);
            ((ButtonBase)dialog.FindName("PART_CloseButton")!).PerformClick();
            Check(closeResult.IsCompletedSuccessfully && closeResult.Result == ContentDialogResult.None,
                "ContentDialog close button did not complete its actual result");
        }
        finally
        {
            dialog.Hide();
            owner.Content = null;
            owner.Close();
            app.MainWindow = previousMainWindow;
            app.ShutdownMode = previousShutdownMode;
        }
        // The lifecycle above completed. Keep its populated presentation available
        // for the catalog's final offscreen render, without leaving an open dialog.
        dialog.Visibility = Visibility.Visible;
        Layout(host);
        RequireInk(dialog);
    }

    private static void Flyout(FlyoutPresenter presenter, FrameworkElement host)
    {
        var border = (Border)host;
        var target = new Button { Content = "Open details", Width = 180 };
        border.Child = target;
        int actions = 0, opened = 0, closed = 0;
        var action = new Button { Content = "Apply detail", Command = new RelayCommand(() => actions++) };
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = "Flyout details" });
        content.Children.Add(action);
        presenter.Content = content;
        var flyout = new CatalogFlyout(presenter);
        flyout.Opened += (_, _) => opened++;
        flyout.Closed += (_, _) => closed++;
        Layout(host);
        try
        {
            flyout.ShowAt(target);
            Layout(presenter);
            Check(flyout.IsOpen && presenter.IsOpen && opened == 1 && ContainsText(presenter, "Flyout details"),
                "Flyout did not open/populate its real presenter");
            action.PerformClick();
            Check(actions == 1, "Flyout content command did not execute");
            RequireInk(presenter);
        }
        finally
        {
            flyout.Hide();
        }
        Check(!flyout.IsOpen && !presenter.IsOpen && closed == 1, "Flyout presenter did not close with its owner");
        border.Child = presenter;
        Layout(host);
    }

    private static void Info(InfoBar bar, FrameworkElement host)
    {
        int actions = 0, closed = 0;
        var action = new Button { Content = "Retry", Command = new RelayCommand(() => actions++) };
        bar.Title = "Catalog status";
        bar.Message = "Waiting for confirmation";
        bar.Severity = InfoBarSeverity.Warning;
        bar.ActionButton = action;
        bar.IsOpen = true;
        bar.Closed += (_, _) => closed++;
        Layout(host);
        Check(ContainsText(bar, bar.Title) && ContainsText(bar, bar.Message), "InfoBar lost its message/title");
        action.PerformClick();
        Check(actions == 1, "InfoBar action command did not execute");
        RequireInk(bar);
        ((ButtonBase)bar.FindName("PART_CloseButton")!).PerformClick();
        Check(!bar.IsOpen && bar.Visibility == Visibility.Collapsed && closed == 1, "InfoBar close button did not close exactly once");
        bar.Message = "Completed successfully";
        bar.Severity = InfoBarSeverity.Success;
        bar.IsOpen = true;
        Layout(host);
        Check(ContainsText(bar, bar.Message), "InfoBar reopen did not show the changed message");
        RequireInk(bar);
    }

    private static void Toast(ToastNotificationHost owner, ToastNotificationItem? original, FrameworkElement host)
    {
        ((Border)host).Child = owner;
        owner.Width = 480;
        owner.Height = 260;
        owner.ToastWidth = 360;
        owner.Position = ToastPosition.TopRight;
        var toast = original ?? owner.ShowInformation("Catalog notification", "The document is ready", TimeSpan.FromSeconds(30));
        if (original != null)
        {
            toast.Title = "Catalog notification";
            toast.Message = "The document is ready";
            owner.ShowToast(toast);
        }
        toast.IsAutoDismissEnabled = false;
        int actions = 0, actionEvents = 0, closeEvents = 0;
        var action = new Button { Content = "Review", Command = new RelayCommand(() => actions++) };
        toast.ActionButton = action;
        toast.ActionButtonClick += (_, _) => actionEvents++;
        toast.Closed += (_, _) => closeEvents++;
        Layout(host);
        Check(owner.Children.Contains(toast) && ContainsText(toast, "Catalog notification") && ContainsText(toast, "The document is ready"),
            "Toast host did not present its actual notification item");
        action.PerformClick();
        Check(actions == 1 && actionEvents == 1, "Toast action did not invoke both its command and notification event");
        RequireInk(toast);
        ((ButtonBase)toast.FindName("PART_CloseButton")!).PerformClick();
        Check(!toast.IsOpen && !owner.Children.Contains(toast) && closeEvents == 1,
            "Toast close did not remove the item from its real host");
        toast.Title = "Updated notification";
        toast.Message = "Ready to continue";
        toast.IsOpen = true;
        owner.ShowToast(toast);
        Layout(host);
        Check(owner.Children.Count == 1 && ContainsText(toast, "Updated notification"), "Toast host did not present the reopened notification");
        RequireInk(toast);
    }

    private static void Tooltip(ToolTip tip, FrameworkElement host)
    {
        var border = (Border)host;
        var target = new Button { Content = "Hint target", Width = 180 };
        border.Child = target;
        var label = new TextBlock { Text = "Detailed help" };
        tip.Content = label;
        tip.PlacementTarget = target;
        tip.ShowDuration = int.MaxValue;
        int opened = 0, closed = 0;
        tip.Opened += (_, _) => opened++;
        tip.Closed += (_, _) => closed++;
        Layout(host);
        try
        {
            tip.IsOpen = true;
            Layout(tip);
            Check(tip.IsOpen && opened == 1 && ContainsText(tip, "Detailed help"), "ToolTip did not open with its real content");
            label.Text = "Updated help";
            Layout(tip);
            Check(ContainsText(tip, "Updated help"), "ToolTip missed a content update");
            RequireInk(tip);
        }
        finally
        {
            tip.IsOpen = false;
        }
        Check(!tip.IsOpen && closed == 1, "ToolTip did not deliver one close event");
        tip.PlacementTarget = null;
        border.Child = tip;
        Layout(host);
    }

    private static void Splash(SplashScreenPresenter splash, FrameworkElement host)
    {
        splash.Width = 240;
        splash.Height = 160;
        splash.Stretch = Stretch.Uniform;
        var first = new DrawingImage(new GeometryDrawing(Brushes.Red, null, new EllipseGeometry(new Point(40, 30), 40, 30)));
        var second = new DrawingImage(new GeometryDrawing(Brushes.Blue, null, new RectangleGeometry(new Rect(0, 0, 80, 60))));
        splash.Source = first;
        Layout(host);
        var image = (Image)splash.FindName("PART_Image")!;
        Check(splash.HasImage && ReferenceEquals(image.Source, first), "Splash presenter did not bind its initial image source");
        var before = RequireInk(splash);
        splash.Source = null;
        Check(!splash.HasImage && image.Source == null, "Splash presenter did not enter its empty state");
        splash.Source = second;
        Layout(host);
        Check(splash.HasImage && ReferenceEquals(image.Source, second), "Splash presenter did not recover with the replacement image");
        var after = RequireInk(splash);
        Check(!before.AsSpan().SequenceEqual(after), "Splash source replacement did not change native pixels");
    }

    private static void Title(TitleBar bar, FrameworkElement host)
    {
        bar.Width = 560;
        bar.Height = 32;
        bar.Title = "Catalog title";
        int leftClicks = 0, minimize = 0, maximize = 0, close = 0;
        var left = new Button { Content = "Save", Command = new RelayCommand(() => leftClicks++) };
        bar.LeftWindowCommands = left;
        bar.MinimizeClicked += (_, _) => minimize++;
        bar.MaximizeRestoreClicked += (_, _) => maximize++;
        bar.CloseClicked += (_, _) => close++;
        Layout(host);
        Check(ContainsText(bar, "Catalog title"), "TitleBar caption is missing");
        left.PerformClick();
        ((TitleBarButton)bar.FindName("PART_MinimizeButton")!).PerformClick();
        var maximizeButton = (TitleBarButton)bar.FindName("PART_MaximizeButton")!;
        maximizeButton.PerformClick();
        ((TitleBarButton)bar.FindName("PART_CloseButton")!).PerformClick();
        Check(leftClicks == 1 && minimize == 1 && maximize == 1 && close == 1, "TitleBar content/caption button events did not execute");
        bar.Title = "Updated catalog title";
        bar.IsMaximized = true;
        Layout(host);
        Check(ContainsText(bar, bar.Title) && maximizeButton.Kind == TitleBarButtonKind.Restore,
            "TitleBar caption or maximize-to-restore presentation did not update");
        RequireInk(bar);
    }

    private static void TitleButton(TitleBarButton button, FrameworkElement host)
    {
        button.Width = 46;
        button.Height = 32;
        button.Kind = TitleBarButtonKind.Minimize;
        int actions = 0;
        button.Command = new RelayCommand(() => actions++);
        Layout(host);
        var before = RequireInk(button);
        button.PerformClick();
        Check(actions == 1, "TitleBarButton did not invoke its command");
        button.Kind = TitleBarButtonKind.Restore;
        Layout(host);
        var after = RequireInk(button);
        Check(!before.AsSpan().SequenceEqual(after), "TitleBarButton kind change did not alter its native glyph");
    }

    private static void Commands(WindowCommandBar bar, FrameworkElement host)
    {
        int leftCount = 0, rightCount = 0;
        var left = new Button { Content = "Left command", Command = new RelayCommand(() => leftCount++) };
        var right = new Button { Content = "Right command", Command = new RelayCommand(() => rightCount++) };
        bar.LeftCommands = left;
        bar.RightCommands = right;
        bar.Title = "Window commands";
        bar.IsTitleVisible = true;
        bar.Width = 560;
        bar.Height = 40;
        Layout(host);
        Check(ContainsText(bar, bar.Title) && ContainsText(bar, "Left command") && ContainsText(bar, "Right command"),
            "WindowCommandBar did not present its caption/command slots");
        left.PerformClick();
        right.PerformClick();
        Check(leftCount == 1 && rightCount == 1, "WindowCommandBar commands did not execute");
        bar.Title = "Updated window commands";
        Layout(host);
        Check(ContainsText(bar, bar.Title), "WindowCommandBar title did not update");
        RequireInk(bar);
    }

    private static byte[] RequireInk(FrameworkElement element)
    {
        Check(element.RenderSize.Width > 0 && element.RenderSize.Height > 0, $"{element.GetType().Name} has no populated rendered size");
        if (element is Control control) Check(control.TemplateRootInternal != null, $"{element.GetType().Name} lost its authored template");
        var context = RenderContext.Current ?? throw new InvalidOperationException("Catalog has no native render context");
        var pixels = NativeControlRenderingSmoke.Capture(element, context);
        Check(NativeControlRenderingSmoke.HasInk(pixels), $"Populated {element.GetType().Name} did not produce native ink");
        return pixels;
    }

    private static bool ContainsText(DependencyObject owner, string text) =>
        Descendants<TextBlock>(owner).Any(block => block.Text == text) || Descendants<AccessText>(owner).Any(block => block.Text == text);

    private sealed class CatalogFlyout(FlyoutPresenter presenter) : FlyoutBase
    {
        protected override Control CreatePresenter() => presenter;
    }
}
