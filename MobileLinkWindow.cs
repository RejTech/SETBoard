using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using QRCoder;
using System.IO;

namespace SETBoard;

/// <summary>
/// 「班级联动」连接弹窗：展示二维码与地址，手机扫码即可遥控翻页、上传照片。
/// </summary>
internal sealed class MobileLinkWindow : Window
{
    public MobileLinkWindow(string url)
    {
        Title = "班级联动";
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(AppTheme.WindowBg);
        RequestedThemeVariant = AppTheme.Variant;
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");

        Content = BuildContent(url);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        WindowFx.FadeIn(this);
    }

    private Control BuildContent(string url)
    {
        var panel = new StackPanel { Margin = new Thickness(26, 22, 26, 22), Spacing = 14 };

        panel.Children.Add(new TextBlock
        {
            Text = "班级联动",
            FontSize = 19,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.GetBrush("PrimaryTextBrush"),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "手机扫码即可遥控翻页、上传照片到白板",
            FontSize = 12.5,
            Foreground = AppTheme.GetBrush("SecondaryTextBrush"),
        });

        // 二维码（固定白底，保证可扫）
        var qrCard = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new Image
            {
                Width = 220,
                Height = 220,
                Source = CreateQr(url),
            },
        };
        panel.Children.Add(qrCard);

        panel.Children.Add(new TextBlock
        {
            Text = url,
            FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 260,
            Foreground = AppTheme.GetBrush("PrimaryTextBrush"),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "手机与电脑需连接同一网络；PPT 模式下可远程翻页并同步批注。",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 260,
            Foreground = AppTheme.GetBrush("SecondaryTextBrush"),
        });

        var close = new Button
        {
            Content = "关闭",
            Height = 38,
            Padding = new Thickness(28, 0, 28, 0),
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Background = AppTheme.GetBrush("ToolActiveBgBrush"),
            Foreground = AppTheme.GetBrush("PrimaryTextBrush"),
        };
        close.Click += (_, _) => Close();
        panel.Children.Add(close);

        return panel;
    }

    /// <summary>用 QRCoder 生成 PNG 字节并载入为 Avalonia 位图。</summary>
    private static Bitmap CreateQr(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.Q);
        byte[] png = new PngByteQRCode(data).GetGraphic(8);
        using var stream = new MemoryStream(png);
        return new Bitmap(stream);
    }
}
