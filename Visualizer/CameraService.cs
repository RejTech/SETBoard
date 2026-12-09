using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace SETBoard.Visualizer;

/// <summary>
/// 摄像头服务：枚举设备、切换设备、旋转画面。
/// 采用 Windows.Media.Capture.MediaCapture（WinRT）方案：
/// - 无需第三方原生库（OpenCVSharp 体积大、DirectShow 需要大量 P/Invoke）
/// - 通过 MediaFrameReader 以 CPU 内存方式逐帧取图，直接转成 Avalonia 可渲染的像素
/// - 启用 windows TFM 后 WinRT 投影由 .NET SDK 自带，零额外包依赖
/// 若本机无摄像头或初始化失败，自动回退到内置测试图，保证界面可用。
/// </summary>
internal sealed class CameraService
{
    private MediaCapture? _media;
    private MediaFrameReader? _reader;
    private bool _disposed;
    private int _loopToken;

    /// <summary>当前选中的摄像头设备 ID。</summary>
    public string? DeviceId { get; private set; }

    /// <summary>画面旋转角度（0 / 90 / 180 / 270）。</summary>
    public int Rotation { get; set; }

    /// <summary>视频流尺寸（像素）。</summary>
    public Size VideoSize { get; private set; } = new(1280, 720);

    /// <summary>是否正在使用真实摄像头（false 表示回退到测试图）。</summary>
    public bool IsRealCamera { get; private set; }

    /// <summary>视频帧数据就绪（BGRA32 像素）。</summary>
    public event Action<FrameData>? FrameReady;

    /// <summary>枚举本机所有可用摄像头设备。</summary>
    public static List<(string Id, string Name)> EnumerateDevices()
    {
        var list = new List<(string Id, string Name)>();
        try
        {
            var infos = DeviceInformation
                .FindAllAsync(DeviceClass.VideoCapture)
                .AsTask().GetAwaiter().GetResult();
            foreach (var info in infos)
                list.Add((info.Id, info.Name));
        }
        catch { }
        return list;
    }

    /// <summary>初始化（或重新初始化）摄像头。</summary>
    public async Task<bool> InitializeAsync(string? deviceId = null)
    {
        if (_disposed) return false;

        await StopAsync();

        try
        {
            var settings = new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Video,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            };
            if (!string.IsNullOrEmpty(deviceId))
                settings.VideoDeviceId = deviceId;

            _media = new MediaCapture();
            await _media.InitializeAsync(settings);

            // 选一路彩色视频源
            var source = _media.FrameSources.Values
                .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                ?? _media.FrameSources.Values.FirstOrDefault();
            if (source is null) throw new InvalidOperationException("未找到视频源");

            // 优先选择 BGRA8 格式
            var format = source.SupportedFormats
                .FirstOrDefault(f => f.Subtype == MediaEncodingSubtypes.Bgra8)
                ?? source.SupportedFormats.FirstOrDefault();
            if (format is not null)
                await source.SetFormatAsync(format);

            _reader = await _media.CreateFrameReaderAsync(source);
            _reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            _reader.FrameArrived += OnFrameArrived;
            await _reader.StartAsync();

            if (format is not null)
                VideoSize = new Size(format.VideoFormat.Width, format.VideoFormat.Height);

            DeviceId = deviceId;
            IsRealCamera = true;
            return true;
        }
        catch
        {
            await StopAsync();
            IsRealCamera = false;
            DeviceId = deviceId;
            StartTestPattern();
            return false;
        }
    }

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        try
        {
            using var reference = sender.TryAcquireLatestFrame();
            var software = reference?.VideoMediaFrame?.SoftwareBitmap;
            if (software is null) return;

            using var bgra = software.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                ? SoftwareBitmap.Copy(software)
                : SoftwareBitmap.Convert(
                    software,
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied);

            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            int stride = w * 4;

            var buffer = new Windows.Storage.Streams.Buffer((uint)(stride * h))
            {
                Length = (uint)(stride * h),
            };
            bgra.CopyToBuffer(buffer);

            var bytes = new byte[stride * h];
            using (var reader = DataReader.FromBuffer(buffer))
                reader.ReadBytes(bytes);

            FrameReady?.Invoke(new FrameData(bytes, w, h, stride));
        }
        catch { }
    }

    /// <summary>无摄像头时用渐变测试图占位，保证缩放/批注/拍照链路可验证。</summary>
    private void StartTestPattern()
    {
        int token = ++_loopToken;

        _ = Task.Run(async () =>
        {
            while (!_disposed && token == _loopToken)
            {
                try
                {
                    int w = (int)VideoSize.Width;
                    int h = (int)VideoSize.Height;
                    int stride = w * 4;
                    var pixels = new byte[stride * h];

                    for (int y = 0; y < h; y++)
                    {
                        byte r = (byte)(24 + y * 160 / h);
                        byte g = (byte)(50 + y * 120 / h);
                        byte b = (byte)(110 + y * 110 / h);
                        int row = y * stride;
                        for (int x = 0; x < w; x++)
                        {
                            int i = row + x * 4;
                            pixels[i] = b;
                            pixels[i + 1] = g;
                            pixels[i + 2] = r;
                            pixels[i + 3] = 255;
                        }
                    }

                    var data = new FrameData(pixels, w, h, stride);
                    Dispatcher.UIThread.Post(() => FrameReady?.Invoke(data), DispatcherPriority.Render);
                    await Task.Delay(33);
                }
                catch
                {
                    await Task.Delay(200);
                }
            }
        });
    }

    /// <summary>切换到下一个摄像头设备。</summary>
    public async Task<bool> SwitchToNextAsync()
    {
        var devices = EnumerateDevices();
        if (devices.Count <= 1) return false;

        int current = devices.FindIndex(d => d.Id == DeviceId);
        var next = devices[(current + 1) % devices.Count];
        var ok = await InitializeAsync(next.Id);
        if (!ok) StartTestPattern();
        return ok;
    }

    /// <summary>旋转画面 90°（顺时针）。</summary>
    public Task RotateAsync()
    {
        Rotation = (Rotation + 90) % 360;
        return Task.CompletedTask;
    }

    private async Task StopAsync()
    {
        _loopToken++; // 让旧的测试图循环退出
        try
        {
            if (_reader is not null)
            {
                _reader.FrameArrived -= OnFrameArrived;
                await _reader.StopAsync();
                _reader.Dispose();
                _reader = null;
            }
        }
        catch { }

        try
        {
            _media?.Dispose();
        }
        catch { }
        _media = null;
        IsRealCamera = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
    }

    /// <summary>一帧 BGRA32 像素数据。</summary>
    internal readonly record struct FrameData(byte[] Pixels, int Width, int Height, int Stride);
}
