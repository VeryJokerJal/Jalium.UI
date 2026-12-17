using Android.App;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Window = Jalium.UI.Window;
using Button = Jalium.UI.Controls.Button;
using TextBlock = Jalium.UI.Controls.TextBlock;
using StackPanel = Jalium.UI.Controls.StackPanel;
using Orientation = Jalium.UI.Controls.Orientation;

namespace Jalium.UI.NuGetTest.Android;

[Activity(
    Label = "NuGet Test",
    MainLauncher = true,
    Theme = "@android:style/Theme.NoTitleBar.Fullscreen")]
public partial class MainActivity : JaliumActivity
{
    static partial void TrackWindow(Window window);

    protected override JaliumApp CreateHostedApp()
    {
        var window = new Window
        {
            Title = "NuGet Package Test - Android",
            Background = new SolidColorBrush(Color.FromRgb(30, 30, 46))
        };

        var root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(20, 0, 20, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        root.Children.Add(new TextBlock
        {
            Text = "Jalium.UI.Android\nNuGet 包测试成功！",
            FontSize = 24,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Foreground = new SolidColorBrush(Colors.White),
            HorizontalAlignment = HorizontalAlignment.Center
        });

        var label = new TextBlock
        {
            Text = "点击测试",
            FontSize = 20,
            Foreground = new SolidColorBrush(Colors.White)
        };
        var button = new Button
        {
            Content = label,
            Margin = new Thickness(0, 24, 0, 0),
            Padding = new Thickness(24, 12, 24, 12)
        };
        // The same window should still receive exactly one click per tap
        // after its Activity and surface have been replaced.
        int clicks = 0;
        button.Click += (_, _) => label.Text = $"已点击 {++clicks} 次";
        root.Children.Add(button);

        window.Content = root;
        TrackWindow(window);

        var builder = AppBuilder.CreateBuilder();
        builder.ConfigureApplication(app => app.MainWindow = window);
        return builder.Build();
    }
}
