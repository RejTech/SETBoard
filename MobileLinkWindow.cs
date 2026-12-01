using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using QRCoder;

namespace SETBoard;

/// <summary>「班级联动」连接窗：展示二维码与访问地址，手机扫码后即可操作。</summary>
internal sealed class MobileLinkWindow : Window
{
    private readonly TextBlock _title;
    private readonly TextBlock _urlText;
    private readonly TextBlock _hint;

    public MobileLinkWindow(string url)
    {
        Title = "班级联动";
        Width = 360;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(AppTheme.WindowBg);
        RequestedThemeVariant = AppTheme.Variant;
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");

        _title = new TextBlock
        {
            Text = "班级联动",
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.GetBrush("PrimaryTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        var qrImage = new Image
        {
            Width = 236,
            Height = 236,
            Stretch = Stretch.Uniform,
            Source = CreateQr(url),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        RenderOptions.SetBitmapInterpolationMode(qrImage, BitmapInterpolationMode.HighQuality);

        var qrBox = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = qrImage,
        };

        _urlText = new TextBlock
        {
            Text = url,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppTheme.GetBrush("PrimaryTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        _hint = new TextBlock
        {
            Text = "请让手机连接到与电脑相同的网络，\n扫码后在浏览器中翻页或上传照片。\n若手机打不开，请在 Windows 防火墙中允许 SETBoard 访问网络。",
            FontSize = 12.5,
            LineHeight = 20,
            TextAlignment = TextAlignment.Center,
            Foreground = AppTheme.GetBrush("SecondaryTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        Content = new StackPanel
        {
            Margin = new Thickness(22, 20, 22, 22),
            Spacing = 14,
            Children = { _title, qrBox, _urlText, _hint },
        };

        AppTheme.Changed += OnThemeChanged;
        Closed += (_, _) => AppTheme.Changed -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        Background = new SolidColorBrush(AppTheme.WindowBg);
        RequestedThemeVariant = AppTheme.Variant;
        _title.Foreground = AppTheme.GetBrush("PrimaryTextBrush");
        _urlText.Foreground = AppTheme.GetBrush("PrimaryTextBrush");
        _hint.Foreground = AppTheme.GetBrush("SecondaryTextBrush");
    }

    private static Bitmap? CreateQr(string text)
    {
        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(8);
            using var stream = new MemoryStream(png);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }
}
