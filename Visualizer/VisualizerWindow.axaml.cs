using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SETBoard.Board;

namespace SETBoard.Visualizer;

/// <summary>
/// 视频展台主窗口：实时摄像头画面 + 批注 + 拍照 / 扫描 / 相册 / 画面设置。
/// </summary>
public partial class VisualizerWindow : Window
{
    private readonly AlbumService _album = new();
    private bool _albumOpen;
    private bool _settingsOpen;
    private int _toastToken;
    private DispatcherTimer? _toastTimer;

    public VisualizerWindow()
    {
        InitializeComponent();

        VizCanvas.Album = _album;
        VizCanvas.CameraUnavailable += () => ShowToast("未检测到摄像头，已使用占位画面");

        // 恢复上次设置
        _album.Load();
        if (_album.LastRotation != 0)
        {
            for (int i = 0; i < _album.LastRotation / 90; i++)
                VizCanvas.Rotate();
        }

        if (!string.IsNullOrEmpty(_album.LastDeviceId))
        {
            Dispatcher.UIThread.Post(async () =>
            {
                await VizCanvas.Camera.InitializeAsync(_album.LastDeviceId);
            }, DispatcherPriority.Background);
        }

        AppTheme.Changed += (_, _) => RequestedThemeVariant = AppTheme.Variant;
        RequestedThemeVariant = AppTheme.Variant;

        RefreshThumbnails();
    }

    // ── 工具切换 ──────────────────────────────
    private void OnToolClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag) return;
        if (!Enum.TryParse<BoardTool>(tag, out var tool)) return;

        VizCanvas.SetTool(tool);
        PanButton.Classes.Set("active", tool == BoardTool.Pan);
        PenButton.Classes.Set("active", tool == BoardTool.Pen);
    }

    private void OnUndoClick(object? sender, RoutedEventArgs e)
    {
        if (VizCanvas.Undo()) ShowToast("已撤销");
        else ShowToast("没有可撤销的批注");
    }

    private void OnRedoClick(object? sender, RoutedEventArgs e) => ShowToast("暂不支持重做");

    // ── 拍照 ──────────────────────────────
    private void OnPhotoClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var composite = VizCanvas.CaptureComposite();
            var raw = VizCanvas.GetRawFrame();
            if (composite is null && raw is null)
            {
                ShowToast("画面尚未就绪");
                return;
            }

            _album.AddPhoto(composite, raw);
            ShowToast($"已拍照，共 {_album.Count} 张");

            // 拍照后自动切换到该照片，便于继续批注
            var latest = _album.Photos.FirstOrDefault();
            if (latest is not null && VizCanvas.ShowPhoto(latest.FilePath))
                LiveButton.IsVisible = true;

            RefreshThumbnails();
        }
        catch (Exception ex)
        {
            ShowToast($"拍照失败：{ex.Message}");
        }
    }

    // ── 扫描 ──────────────────────────────
    private void OnScanClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var scanned = VizCanvas.ScanCurrent();
            if (scanned is null)
            {
                ShowToast("无法识别纸张，请让纸张占据画面主体");
                return;
            }

            _album.AddPhoto(scanned, scanned);
            ShowToast($"已扫描，共 {_album.Count} 张");

            var latest = _album.Photos.FirstOrDefault();
            if (latest is not null && VizCanvas.ShowPhoto(latest.FilePath))
                LiveButton.IsVisible = true;

            RefreshThumbnails();
        }
        catch (Exception ex)
        {
            ShowToast($"扫描失败：{ex.Message}");
        }
    }

    private void OnReturnLiveClick(object? sender, RoutedEventArgs e)
    {
        VizCanvas.ReturnToLive();
        LiveButton.IsVisible = false;
        ShowToast("已返回实时画面");
    }

    // ── 画面设置 ──────────────────────────────
    private void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        _settingsOpen = !_settingsOpen;
        SettingsPanel.IsVisible = _settingsOpen;
        _albumOpen = false;
        AlbumPanel.IsVisible = false;

        if (_settingsOpen) PopulateDevices();
    }

    private void PopulateDevices()
    {
        CameraDeviceCombo.Items.Clear();
        var devices = CameraService.EnumerateDevices();

        if (devices.Count == 0)
        {
            CameraDeviceCombo.Items.Add("未检测到摄像头");
            return;
        }

        foreach (var (id, name) in devices)
        {
            var item = new ComboBoxItem { Content = name, Tag = id };
            if (id == _album.LastDeviceId || id == VizCanvas.Camera.DeviceId)
                item.IsSelected = true;
            CameraDeviceCombo.Items.Add(item);
        }
    }

    private void OnRotateClick(object? sender, RoutedEventArgs e)
    {
        VizCanvas.Rotate();
        _album.LastRotation = VizCanvas.Rotation;
        ShowToast($"已旋转至 {VizCanvas.Rotation}°");
    }

    private async void OnSwitchCameraClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var devices = CameraService.EnumerateDevices();
            if (devices.Count <= 1)
            {
                ShowToast("仅检测到一个摄像头");
                return;
            }

            var ok = await VizCanvas.Camera.SwitchToNextAsync();
            ShowToast(ok ? "已切换摄像头" : "切换失败，已回退占位画面");
            PopulateDevices();
        }
        catch (Exception ex)
        {
            ShowToast($"切换失败：{ex.Message}");
        }
    }

    // ── 相册 ──────────────────────────────
    private void OnAlbumClick(object? sender, RoutedEventArgs e)
    {
        _albumOpen = !_albumOpen;
        AlbumPanel.IsVisible = _albumOpen;
        _settingsOpen = false;
        SettingsPanel.IsVisible = false;

        if (_albumOpen) PopulateAlbum();
    }

    private void PopulateAlbum()
    {
        AlbumList.Items.Clear();

        foreach (var photo in _album.Photos)
        {
            try
            {
                using var fs = new FileStream(photo.FilePath, FileMode.Open, FileAccess.Read);
                var bitmap = new Bitmap(fs);

                var thumb = new Image
                {
                    Width = 112,
                    Height = 84,
                    Stretch = Stretch.UniformToFill,
                    Source = bitmap,
                };

                var caption = new TextBlock
                {
                    Text = $"#{photo.Index}",
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = AppTheme.GetBrush("SecondaryTextBrush"),
                };

                var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
                stack.Children.Add(thumb);
                stack.Children.Add(caption);

                var box = new Border
                {
                    Padding = new Thickness(5),
                    CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(1),
                    Background = AppTheme.GetBrush("PanelInnerBgBrush"),
                    BorderBrush = AppTheme.GetBrush("PanelInnerBorderBrush"),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = stack,
                };
                box.PointerPressed += (_, _) => OpenAlbumPhoto(photo.Index, photo.FilePath);

                AlbumList.Items.Add(box);
            }
            catch { }
        }
    }

    private void OpenAlbumPhoto(int index, string path)
    {
        _albumOpen = false;
        AlbumPanel.IsVisible = false;

        if (VizCanvas.ShowPhoto(path))
        {
            LiveButton.IsVisible = true;
            ShowToast($"已切换到照片 #{index}");
        }
        else
        {
            ShowToast("无法打开该照片");
        }
    }

    private void RefreshThumbnails()
    {
        ThumbnailsPanel.Items.Clear();
        var recent = _album.Photos.Take(4);

        foreach (var photo in recent)
        {
            try
            {
                using var fs = new FileStream(photo.FilePath, FileMode.Open, FileAccess.Read);
                ThumbnailsPanel.Items.Add(new Image
                {
                    Width = 82,
                    Height = 60,
                    Stretch = Stretch.UniformToFill,
                    Source = new Bitmap(fs),
                });
            }
            catch { }
        }

        ThumbBox.IsVisible = ThumbnailsPanel.Items.Count > 0;
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e) => await ExportAsync(raw: false);

    private async void OnExportRawClick(object? sender, RoutedEventArgs e) => await ExportAsync(raw: true);

    private async Task ExportAsync(bool raw)
    {
        var latest = _album.Photos.FirstOrDefault();
        if (latest is null)
        {
            ShowToast("相册为空");
            return;
        }

        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = raw ? "导出原始照片" : "导出带批注照片",
                SuggestedFileName = $"scan_{latest.Index:D4}",
                DefaultExtension = "png",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("PNG 图片") { Patterns = new[] { "*.png" } },
                },
            });
            if (file is null) return;

            string path = file.Path.LocalPath;
            bool ok = raw
                ? _album.ExportRawPhoto(latest.Index, path)
                : _album.ExportPhoto(latest.Index, path);

            ShowToast(ok ? "已导出" : (raw ? "该照片没有原始图" : "导出失败"));
        }
        catch (Exception ex)
        {
            ShowToast($"导出失败：{ex.Message}");
        }
    }

    private void OnExitClick(object? sender, RoutedEventArgs e) => Close();

    // ── Toast ──────────────────────────────
    private void ShowToast(string message)
    {
        int token = ++_toastToken;
        ToastText.Text = message;
        Toast.Opacity = 0;
        Toast.RenderTransform = new TranslateTransform(0, -8);
        Toast.IsVisible = true;

        Dispatcher.UIThread.Post(() =>
        {
            if (token != _toastToken) return;
            Toast.Opacity = 1;
            Toast.RenderTransform = new TranslateTransform(0, 0);
        }, DispatcherPriority.Render);

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
        _toastTimer.Tick += (_, _) =>
        {
            if (token != _toastToken) return;
            _toastTimer?.Stop();
            _toastTimer = null;
            Toast.Opacity = 0;
            Toast.RenderTransform = new TranslateTransform(0, -8);

            var hide = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            hide.Tick += (_, _) =>
            {
                hide.Stop();
                if (token == _toastToken) Toast.IsVisible = false;
            };
            hide.Start();
        };
        _toastTimer.Start();
    }
}
