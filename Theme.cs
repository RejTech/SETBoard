using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace SETBoard;

/// <summary>
/// 全局外观主题（深色 / 浅色）。
/// XAML 通过 {DynamicResource 键名} 引用颜色，切换时由资源字典统一刷新；
/// 代码创建的浮窗通过 GetBrush / GetColor 取值，并订阅 Changed 重新应用。
/// </summary>
internal static class AppTheme
{
    /// <summary>当前是否为浅色模式。</summary>
    public static bool IsLight { get; private set; }

    /// <summary>主题切换完成时触发（UI 线程）。</summary>
    public static event EventHandler? Changed;

    public static ThemeVariant Variant => IsLight ? ThemeVariant.Light : ThemeVariant.Dark;

    /// <summary>调色板：每个键对应深色与浅色两种取值。</summary>
    private static readonly Dictionary<string, (Color Dark, Color Light)> Palette = new()
    {
        // 窗口 / 悬浮面板
        ["AppWindowBg"] = (Color.Parse("#0C1B24"), Color.Parse("#F4F7FA")),
        ["PanelBorderBrush"] = (Color.Parse("#30FFFFFF"), Color.Parse("#C9D6E0")),
        ["DividerBrush"] = (Color.Parse("#33424D"), Color.Parse("#C5D2DC")),

        // 工具栏按钮
        ["ToolFgBrush"] = (Color.Parse("#B9C8D3"), Color.Parse("#3F5464")),
        ["ToolHoverBgBrush"] = (Color.Parse("#2A3842"), Color.Parse("#E3ECF2")),
        ["ToolPressedBgBrush"] = (Color.Parse("#22303A"), Color.Parse("#D5E1EA")),
        ["ToolActiveBgBrush"] = (Color.Parse("#33424E"), Color.Parse("#D5E3ED")),
        ["ToolActiveHoverBgBrush"] = (Color.Parse("#3B4B58"), Color.Parse("#CBDCE8")),
        ["ToolHoverFgBrush"] = (Color.Parse("#FFFFFF"), Color.Parse("#0B1B24")),
        ["ToolActiveFgBrush"] = (Color.Parse("#FFFFFF"), Color.Parse("#10212D")),

        // 图标 / 文字
        ["IconStrokeBrush"] = (Color.Parse("#C3D1DB"), Color.Parse("#405666")),
        ["IconHoverStrokeBrush"] = (Color.Parse("#FFFFFF"), Color.Parse("#0B1B24")),
        ["IconActiveStrokeBrush"] = (Color.Parse("#FFFFFF"), Color.Parse("#10212D")),
        ["SecondaryTextBrush"] = (Color.Parse("#9FB4C1"), Color.Parse("#5C7284")),
        ["PrimaryTextBrush"] = (Color.Parse("#D5DFE6"), Color.Parse("#22333F")),

        // 弹出菜单 / 二级面板
        ["FlyoutBgBrush"] = (Color.Parse("#1E2A33"), Color.Parse("#FFFFFF")),
        ["FlyoutBorderBrush"] = (Color.Parse("#33424D"), Color.Parse("#C9D6E0")),
        ["MenuHoverBgBrush"] = (Color.Parse("#2C3A45"), Color.Parse("#E8F0F5")),
        ["PanelInnerBgBrush"] = (Color.Parse("#1B2833"), Color.Parse("#EEF4F8")),
        ["PanelInnerBorderBrush"] = (Color.Parse("#2EFFFFFF"), Color.Parse("#C9D6E0")),

        // 插入菜单
        ["InsertBgBrush"] = (Color.Parse("#243440"), Color.Parse("#FFFFFF")),
        ["InsertHoverBgBrush"] = (Color.Parse("#344C5D"), Color.Parse("#EEF5F9")),
        ["InsertFgBrush"] = (Color.Parse("#E8EFF4"), Color.Parse("#22333F")),

        // 右上角缩放
        ["ZoomBadgeBgBrush"] = (Color.Parse("#B3152430"), Color.Parse("#E6F2F7FB")),
        ["ZoomBadgeBorderBrush"] = (Color.Parse("#2B3A45"), Color.Parse("#C9D6E0")),

        // 色板选中描边
        ["SwatchActiveBorderBrush"] = (Color.Parse("#FFFFFF"), Color.Parse("#26333D")),
        ["SwatchDotBorderBrush"] = (Color.Parse("#55FFFFFF"), Color.Parse("#33000000")),

        // 提示条
        ["ToastBgBrush"] = (Color.Parse("#F21D2A34"), Color.Parse("#F2F7FBFE")),
        ["ToastBorderBrush"] = (Color.Parse("#3A4A56"), Color.Parse("#C9D6E0")),

        // 桌面浮窗 / 批注工具条
        ["BarBgBrush"] = (Color.Parse("#F21D2A34"), Color.Parse("#F2F9FCFE")),
        // 桌面批注 / PPT 中央工具栏：比浮窗更通透一点，减少对画面遮挡
        ["AnnotBarBgBrush"] = (Color.Parse("#D91D2A34"), Color.Parse("#D9F9FCFE")),
        ["BarBorderBrush"] = (Color.Parse("#2E3D48"), Color.Parse("#C9D6E0")),
        ["NavBgBrush"] = (Color.Parse("#991D2A34"), Color.Parse("#E6F4F8FB")),
        ["NavBorderBrush"] = (Color.Parse("#2E3D48"), Color.Parse("#C9D6E0")),
        ["NavFgBrush"] = (Color.Parse("#EAF3FA"), Color.Parse("#1B2C38")),
        ["ActiveBrush"] = (Color.Parse("#425462"), Color.Parse("#C6D8E4")),
    };

    /// <summary>把当前主题写入应用资源字典，并同步 Avalonia 主题变体。</summary>
    public static void Apply(Application app)
    {
        app.RequestedThemeVariant = Variant;

        foreach (var (key, pair) in Palette)
        {
            app.Resources[key] = new SolidColorBrush(IsLight ? pair.Light : pair.Dark);
        }

        app.Resources["PanelBrush"] = CreatePanelBrush();
    }

    public static void SetLight(bool light)
    {
        if (IsLight == light) return;
        IsLight = light;
        if (Application.Current is { } app) Apply(app);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Toggle() => SetLight(!IsLight);

    public static Color GetColor(string key) => IsLight ? Palette[key].Light : Palette[key].Dark;

    public static IBrush GetBrush(string key) => new SolidColorBrush(GetColor(key));

    public static Color WindowBg => GetColor("AppWindowBg");

    private static IBrush CreatePanelBrush() => IsLight
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse("#F7FFFFFF"), 0),
                new GradientStop(Color.Parse("#F4FBFE"), 0.55),
                new GradientStop(Color.Parse("#FCFFFFFF"), 1),
            },
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse("#CD243441"), 0),
                new GradientStop(Color.Parse("#C0192733"), 0.55),
                new GradientStop(Color.Parse("#D8111B25"), 1),
            },
        };
}
