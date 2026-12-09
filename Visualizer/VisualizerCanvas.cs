using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SETBoard.Board;

namespace SETBoard.Visualizer;

/// <summary>
/// 视频展台画布：视频流铺在底层，批注图层叠在其上，两者共用同一套缩放/平移变换，
/// 因此视频、笔迹、拍照结果的坐标天然一致。
/// </summary>
internal sealed class VisualizerCanvas : Panel
{
    private readonly Image _videoImage;
    private readonly Canvas _inkOverlay;
    private readonly CameraService _camera = new();

    // 相机（视图）状态
    private double _zoom = 1.0;
    private Vector _offset;
    private bool _isPanning;
    private Point _panStart;
    private Point _lastPointer;

    // 当前工具与笔迹参数
    private BoardTool _currentTool = BoardTool.Pan;
    private uint _inkColor = 0xFFFF6B6B;
    private double _inkWidth = 3.0;

    private readonly List<StrokeInfo> _strokes = new();
    private StrokeInfo? _currentStroke;

    // 视频帧缓冲（复用，避免每帧分配）
    private WriteableBitmap? _frameBitmap;
    private byte[]? _framePixels;
    private int _frameWidth;
    private int _frameHeight;
    private int _frameStride;

    // 照片模式：显示相册里的一张静态照片而非实时流
    private bool _photoMode;

    public VisualizerCanvas()
    {
        ClipToBounds = true;

        _videoImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            RenderTransformOrigin = RelativePoint.Center,
        };
        _inkOverlay = new Canvas { Background = null };

        var inner = new Panel();
        inner.Children.Add(_videoImage);
        inner.Children.Add(_inkOverlay);
        Children.Add(inner);

        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Direct, true);
        AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Direct, true);
        AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Direct, true);
        AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Direct, true);

        _camera.FrameReady += OnFrame;
        _camera.Rotation = 0;

        Dispatcher.UIThread.Post(async () =>
        {
            var ok = await _camera.InitializeAsync();
            if (!ok) CameraUnavailable?.Invoke();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>摄像头不可用时触发（用于提示用户）。</summary>
    public event Action? CameraUnavailable;

    public AlbumService? Album { get; set; }

    public CameraService Camera => _camera;

    public int Rotation => _camera.Rotation;

    public bool IsPhotoMode => _photoMode;

    /// <summary>切换当前工具。</summary>
    public void SetTool(BoardTool tool) => _currentTool = tool;

    public void SetInkColor(uint color) => _inkColor = color;

    public void SetInkWidth(double width) => _inkWidth = width;

    /// <summary>撤销最近一笔。</summary>
    public bool Undo()
    {
        if (_strokes.Count == 0) return false;
        _strokes.RemoveAt(_strokes.Count - 1);
        DrawAllStrokes();
        return true;
    }

    /// <summary>当前工具是否为画笔（供外部判断光标）。</summary>
    public bool IsPenTool => _currentTool is BoardTool.Pen or BoardTool.Highlighter;

    /// <summary>清空批注。</summary>
    public void ClearInk()
    {
        _strokes.Clear();
        _inkOverlay.Children.Clear();
    }

    /// <summary>旋转画面 90°。</summary>
    public void Rotate()
    {
        _camera.Rotation = (_camera.Rotation + 90) % 360;
        _videoImage.RenderTransform = new RotateTransform(_camera.Rotation);
    }

    // ── 帧渲染 ──────────────────────────────
    private void OnFrame(CameraService.FrameData frame)
    {
        if (_photoMode) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_photoMode) return;

            if (_frameBitmap is null
                || _frameWidth != frame.Width
                || _frameHeight != frame.Height)
            {
                _frameWidth = frame.Width;
                _frameHeight = frame.Height;
                _frameStride = frame.Stride;
                _frameBitmap = new WriteableBitmap(
                    new PixelSize(frame.Width, frame.Height),
                    new Vector(96, 96));
                _videoImage.Source = _frameBitmap;
            }

            _framePixels = frame.Pixels;

            using (var locked = _frameBitmap.Lock())
            {
                int rowBytes = Math.Min(locked.RowBytes, frame.Stride);
                for (int y = 0; y < frame.Height; y++)
                {
                    Marshal.Copy(
                        frame.Pixels,
                        y * frame.Stride,
                        IntPtr.Add(locked.Address, y * locked.RowBytes),
                        rowBytes);
                }
            }

            _videoImage.InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    // ── 拍照 / 扫描 ──────────────────────────────
    /// <summary>合成当前画面（视频 + 批注）。</summary>
    public Bitmap? CaptureComposite()
    {
        try
        {
            int w = (int)Math.Round(Bounds.Width);
            int h = (int)Math.Round(Bounds.Height);
            if (w < 4 || h < 4) return GetRawFrame();

            var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
            rtb.Render(this);
            return rtb;
        }
        catch
        {
            return GetRawFrame();
        }
    }

    /// <summary>获取不带批注的原始画面（实时帧或当前照片原图）。</summary>
    public Bitmap? GetRawFrame()
    {
        if (_photoMode) return _videoImage.Source as Bitmap;
        return BuildRawBitmap();
    }

    private WriteableBitmap? BuildRawBitmap()
    {
        if (_framePixels is null || _frameWidth < 2 || _frameHeight < 2) return null;

        var wb = new WriteableBitmap(
            new PixelSize(_frameWidth, _frameHeight),
            new Vector(96, 96));

        using var locked = wb.Lock();
        int rowBytes = Math.Min(locked.RowBytes, _frameStride);
        for (int y = 0; y < _frameHeight; y++)
        {
            Marshal.Copy(
                _framePixels,
                y * _frameStride,
                IntPtr.Add(locked.Address, y * locked.RowBytes),
                rowBytes);
        }
        return wb;
    }

    /// <summary>扫描：裁切纸张区域并输出黑白增强图。</summary>
    public Bitmap? ScanCurrent()
    {
        var raw = _photoMode ? null : BuildRawBitmap();
        if (raw is null) return null;
        return ScanProcessor.Process(raw);
    }

    /// <summary>将相册照片加载到画布继续批注。</summary>
    public bool ShowPhoto(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read);
            var bitmap = new Bitmap(fs);
            _photoMode = true;
            _videoImage.Source = bitmap;
            _videoImage.RenderTransform = new RotateTransform(_camera.Rotation);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>回到实时视频流。</summary>
    public void ReturnToLive()
    {
        if (!_photoMode) return;
        _photoMode = false;
        _videoImage.Source = _frameBitmap;
        _videoImage.RenderTransform = new RotateTransform(_camera.Rotation);
    }

    // ── 交互 ──────────────────────────────
    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Position;
        double factor = e.Delta.Y > 0 ? 1.15 : 1.0 / 1.15;
        double newZoom = Math.Clamp(_zoom * factor, 0.2, 6.0);

        // 以指针位置为锚点缩放
        double cx = p.X - Bounds.Width / 2;
        double cy = p.Y - Bounds.Height / 2;
        _offset = new Vector(
            _offset.X + cx * (1 - factor),
            _offset.Y + cy * (1 - factor));
        _zoom = newZoom;

        ApplyTransform();
        e.Handled = true;
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Position;
        _lastPointer = p;

        if (_currentTool == BoardTool.Pan)
        {
            _isPanning = true;
            _panStart = p - _offset;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (_currentTool is BoardTool.Pen or BoardTool.Highlighter)
        {
            _currentStroke = new StrokeInfo { Color = _inkColor, Width = _inkWidth };
            _currentStroke.Points.Add((ToLocal(p), default));
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Position;

        if (_isPanning)
        {
            _offset = p - _panStart;
            ApplyTransform();
            e.Handled = true;
            return;
        }

        if (_currentStroke is not null)
        {
            _currentStroke.Points.Add((ToLocal(p), default));
            _lastPointer = p;
            RedrawInk();
            e.Handled = true;
        }
    }

    /// <summary>屏幕坐标换算到内容本地坐标（抵消缩放/平移，保证批注与画面同步缩放）。</summary>
    private Point ToLocal(Point screen) => new(
        (screen.X - _offset.X) / _zoom,
        (screen.Y - _offset.Y) / _zoom);

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        if (_currentStroke is not null)
        {
            if (_currentStroke.Points.Count >= 2)
                _strokes.Add(_currentStroke);
            _currentStroke = null;
            RedrawInk();
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void ApplyTransform()
    {
        if (Children.Count == 0) return;
        var inner = Children[0];
        inner.RenderTransform = new MatrixTransform(new Matrix(_zoom, 0, 0, _zoom, _offset.X, _offset.Y));
    }

    /// <summary>重绘批注层（含未完成的笔画）。</summary>
    private void RedrawInk()
    {
        _inkOverlay.Children.Clear();
        foreach (var stroke in _strokes)
            DrawStroke(stroke);
        if (_currentStroke is not null)
            DrawStroke(_currentStroke);
    }

    private void DrawAllStrokes() => RedrawInk();

    private void DrawStroke(StrokeInfo stroke)
    {
        if (stroke.Points.Count < 2) return;

        var path = new Avalonia.Controls.Shapes.Path
        {
            Stroke = new SolidColorBrush(Color.FromUInt32(stroke.Color)),
            StrokeThickness = stroke.Width,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(stroke.Points[0].Pos, false);
            for (int i = 1; i < stroke.Points.Count; i++)
                ctx.LineTo(stroke.Points[i].Pos);
            ctx.EndFigure(false);
        }

        path.Data = geo;
        _inkOverlay.Children.Add(path);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
            child.Measure(availableSize);
        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
            child.Arrange(new Rect(finalSize));
        return finalSize;
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);
        _camera.Dispose();
    }

    private sealed class StrokeInfo
    {
        public uint Color { get; init; }
        public double Width { get; init; }
        public List<(Point Pos, Vector Delta)> Points { get; } = new();
    }
}
