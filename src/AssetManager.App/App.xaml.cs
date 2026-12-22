using System.Windows;
using System.Windows.Media.Imaging;
using AssetManager.Core;

namespace AssetManager.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        var config = ConfigStore.Load();
        ThemeManager.Initialize(ThemeManager.Parse(config.Theme));
        // 为所有窗口统一设置应用图标（包括各种对话框）
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is not Window window || window.Icon is not null) return;
            try
            {
                window.Icon = new BitmapImage(new Uri("pack://application:,,,/AssetManager.App;component/Assets/app.ico", UriKind.Absolute));
            }
            catch
            {
                // 图标资源缺失时忽略
            }
        }), handledEventsToo: true);
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ThemeManager.Shutdown();
        base.OnExit(e);
    }
}
