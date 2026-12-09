using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using SETBoard.Visualizer;

namespace SETBoard;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // 先把主题资源写入应用字典，窗口与浮窗加载时即可直接取到颜色
        AppTheme.Apply(this);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 快捷方式带 --float 启动时直接进入桌面浮窗，不显示主界面
            bool floating = (desktop.Args ?? Array.Empty<string>()).Any(arg =>
                arg.Equals("--float", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--mini", StringComparison.OrdinalIgnoreCase));

            // --visualizer / --camera：进入视频展台模式（独立实例，不走单实例锁）
            bool visualizerMode = (desktop.Args ?? Array.Empty<string>()).Any(arg =>
                arg.Equals("--visualizer", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--camera", StringComparison.OrdinalIgnoreCase));

            if (visualizerMode)
            {
                var vizWindow = new VisualizerWindow();
                desktop.MainWindow = vizWindow;
                // 视频展台不走单实例锁，允许独立启动
                Watchdog.Start();
                base.OnFrameworkInitializationCompleted();
                return;
            }

            // 已有实例在运行：正常启动则唤醒其白板主界面，浮窗启动则忽略本次
            if (!SingleInstance.TryAcquire())
            {
                if (!floating) SingleInstance.NotifyRestore();
                desktop.Shutdown();
            }
            else
            {
                var window = new MainWindow();
                if (floating)
                {
                    window.StartInFloatingMode();
                }
                else
                {
                    desktop.MainWindow = window;
                }

                // 后续实例请求恢复时，显示已有窗口的白板主界面
                SingleInstance.StartListener(window.RestoreFromExternal);

                // 进程守护：非主动退出被结束后自动重启
                Watchdog.Start();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
