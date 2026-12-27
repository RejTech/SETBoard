using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace SETBoard.Board;

public enum BoardTool
{
    Pan,
    Select,
    Pen,
    Highlighter,
    Eraser,
    Line,
    Arrow,
    Rectangle,
    Ellipse,
    Triangle,
    Fill,
}

public enum BackgroundMode
{
    Dark,
    Light,
}

/// <summary>白板画布：无限画布、墨迹、图形、选择与缩放。</summary>
public sealed partial class BoardCanvas : Control
{
    private const double MinZoom = 0.15;
    private const double MaxZoom = 6.0;

    /// <summary>橡皮的擦除半径，按屏幕像素固定，缩放时手感一致。</summary>
    private double _eraserRadiusScreen = 14;

    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private readonly BoardDocument _document = new();
    private double _zoom = 1.0;
    private Vector _offset;
    private bool _cameraInitialized;
    private int _viewAnimationToken;

    private readonly SolidColorBrush _backgroundBrush = new(Colors.White);
    private IBrush? _dotBrush;
    private Color _dotColor;

    // 选中时胶囊工具栏状态
    private SolidItem? _toolbarTarget;
    private Point? _toolbarHoverScreen;
    private int _unfoldModePopupOpen; // >0 表示展开模式选择弹窗打开

    public BoardCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = CrossCursor;
    }

    public event EventHandler? DocumentChanged;
    public event EventHandler? ViewChanged;
    public event EventHandler? SelectionChanged;
    public event EventHandler? PageChanged;
    /// <summary>使用「移动」工具或中键拖动画布时触发，参数为本次屏幕位移。</summary>
    public event EventHandler<Vector>? Panned;

    public BoardDocument Document => _document;
    public UndoStack History { get; } = new();
    public BoardTool Tool { get; private set; } = BoardTool.Pen;
    public uint InkColor { get; private set; } = 0xFFFFFFFF;
    public double InkWidth { get; private set; } = 4;
    public double Zoom => _zoom;
    /// <summary>当前视图平移量（屏幕坐标），与笔迹渲染使用同一来源，可据此同步外部页面平移。</summary>
    public Vector ViewOffset => _offset;

    /// <summary>立即设置视图平移量（不带动画），用于外部页面与笔迹同步复位。</summary>
    public void SetViewOffsetInstant(Vector offset) => SetViewInstant(_zoom, offset);

    /// <summary>立即设置缩放与平移（不带动画），用于外部页面与笔迹同步复位。</summary>
    public void SetViewInstant(double zoom, Vector offset)
    {
        _viewAnimationToken++;
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        _offset = offset;
        _cameraInitialized = true;
        ViewChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>PPT 模式：锁定视图，禁止滚轮 / 双指手势缩放和平移。</summary>
    public bool ZoomLocked { get; set; }
    public bool ShowGrid => _document.ShowGrid;

    /// <summary>橡皮半径（屏幕像素），指示圈与实际擦除范围同步。</summary>
    public double EraserSize => _eraserRadiusScreen;

    public void SetEraserSize(double radius)
    {
        _eraserRadiusScreen = Math.Clamp(radius, 4, 64);
        if (Tool == BoardTool.Eraser || _interaction == Interaction.Erasing) InvalidateVisual();
    }

    public IReadOnlyCollection<BoardItem> Selection => _selection;

    public void SetTool(BoardTool tool)
    {
        Tool = tool;
        if (tool != BoardTool.Eraser) _eraserScreen = null;
        Cursor = tool switch
        {
            BoardTool.Select => ArrowCursor,
            BoardTool.Pan => HandCursor,
            BoardTool.Eraser => HandCursor,
            BoardTool.Fill => HandCursor,
            _ => CrossCursor,
        };
        InvalidateVisual();
    }

    public void SetInkColor(uint color)
    {
        InkColor = color;
    }

    public void SetInkWidth(double width)
    {
        InkWidth = Math.Clamp(width, 1, 40);
    }

    public BackgroundMode BackgroundModeEnum { get; private set; } = BackgroundMode.Dark;

    public void ToggleBackground()
    {
        if (BackgroundModeEnum == BackgroundMode.Dark)
        {
            SetBackground(0xFFFFFFFF);
            BackgroundModeEnum = BackgroundMode.Light;
        }
        else
        {
            SetBackground(0xFF0C1B24);
            BackgroundModeEnum = BackgroundMode.Dark;
        }
    }

    public void SetShowGrid(bool show)
    {
        _document.ShowGrid = show;
        InvalidateVisual();
        DocumentChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetBackground(uint background)
    {
        _document.Background = background;
        BackgroundModeEnum = (background & 0xFFFFFF) == 0xFFFFFFFF ? BackgroundMode.Light : BackgroundMode.Dark;
        InvalidateVisual();
        DocumentChanged?.Invoke(this, EventArgs.Empty);
    }

    public int PageCount => _document.Pages.Count;
    public int PageNumber => _document.CurrentPageIndex + 1;

    /// <summary>跳转到指定页码（从 1 开始）。</summary>
    public void GoToPage(int number)
    {
        int target = Math.Clamp(number - 1, 0, PageCount - 1);
        if (target == _document.CurrentPageIndex) return;
        CancelActiveInteraction();
        _selection.Clear();
        History.Clear();
        _document.CurrentPageIndex = target;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        PageChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    public void PreviousPage() => GoToPage(PageNumber - 1);

    /// <summary>PPT 模式：跳转到与幻灯片页码对应的批注页，不足则补空白页。
    /// 每页笔迹独立保留，回到同一页时原笔迹恢复显示。</summary>
    public void GoToSlidePage(int slideNumber)
    {
        if (slideNumber < 1) return;
        CancelActiveInteraction();
        while (_document.Pages.Count < slideNumber)
        {
            _document.Pages.Add(new BoardPage());
        }
        GoToPage(slideNumber);
    }

    public void NextPage() => GoToPage(PageNumber + 1);

    public void AddPage()
    {
        int insertAt = _document.CurrentPageIndex + 1;
        _document.Pages.Insert(insertAt, new BoardPage());
        History.Clear();
        _document.CurrentPageIndex = insertAt;
        _selection.Clear();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        PageChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    public void DeleteCurrentPage()
    {
        if (PageCount <= 1) return;
        CancelActiveInteraction();
        int index = Math.Clamp(_document.CurrentPageIndex, 0, PageCount - 1);
        _document.Pages.RemoveAt(index);
        _document.CurrentPageIndex = Math.Min(index, PageCount - 1);
        _selection.Clear();
        History.Clear();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        PageChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    public void SetDocument(BoardDocument document, bool resetView = true)
    {
        CancelActiveInteraction();
        _document.ReplaceWith(document);
        _selection.Clear();
        History.Clear();
        if (resetView)
        {
            _cameraInitialized = false;
        }

        SelectionChanged?.Invoke(this, EventArgs.Empty);
        DocumentChanged?.Invoke(this, EventArgs.Empty);
        PageChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    public void Undo()
    {
        History.Undo(_document);
        _selection.RemoveWhere(item => !_document.Items.Contains(item));
        OnHistoryChanged();
    }

    public void Redo()
    {
        History.Redo(_document);
        _selection.RemoveWhere(item => !_document.Items.Contains(item));
        OnHistoryChanged();
    }

    private void OnHistoryChanged()
    {
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        DocumentChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    public void DeleteSelection()
    {
        if (_selection.Count == 0) return;
        var removed = _selection.ToList();
        foreach (var item in removed)
        {
            _document.Items.Remove(item);
        }

        _selection.Clear();
        History.Push(new ChangeCommand(removed, Array.Empty<BoardItem>()));
        OnHistoryChanged();
    }

    /// <summary>克隆选中的立体图形（仅对单个 SolidItem 有效）。</summary>
    public void CloneSelection()
    {
        if (_selection.Count != 1 || _selection.First() is not SolidItem solid) return;

        var clone = new SolidItem
        {
            Kind = solid.Kind,
            CenterX = solid.CenterX + 40,
            CenterY = solid.CenterY + 40,
            Size = solid.Size,
            Height = solid.Height,
            Yaw = solid.Yaw,
            Pitch = solid.Pitch,
            Color = solid.Color,
            Width = solid.Width,
            FaceColors = new Dictionary<int, uint>(solid.FaceColors),
        };

        _document.Items.Add(clone);
        History.Push(new ChangeCommand(Array.Empty<BoardItem>(), new[] { clone }));
        _selection.Clear();
        _selection.Add(clone);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        DocumentChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    public void ClearBoard()
    {
        if (_document.Items.Count == 0) return;
        var removed = _document.Items.ToList();
        _document.Items.Clear();
        _selection.Clear();
        History.Push(new ChangeCommand(removed, Array.Empty<BoardItem>()));
        OnHistoryChanged();
    }

    public void ResetView()
    {
        AnimateView(1.0, new Vector(Bounds.Width / 2, Bounds.Height / 2));
    }

    public void FitToContent()
    {
        if (Bounds.Width < 10 || Bounds.Height < 10) return;
        var content = _document.ContentBounds(64);
        if (content.Width < 1 || content.Height < 1)
        {
            ResetView();
            return;
        }

        double zoom = Math.Min(Bounds.Width / content.Width, Bounds.Height / content.Height);
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        var offset = new Vector(
            Bounds.Width / 2 - (content.X + content.Width / 2) * zoom,
            Bounds.Height / 2 - (content.Y + content.Height / 2) * zoom);
        AnimateView(zoom, offset);
    }

    private void AnimateView(double targetZoom, Vector targetOffset)
    {
        int token = ++_viewAnimationToken;
        double startZoom = _zoom;
        Vector startOffset = _offset;
        var started = DateTime.UtcNow;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            if (token != _viewAnimationToken)
            {
                timer.Stop();
                return;
            }

            double progress = Math.Clamp((DateTime.UtcNow - started).TotalMilliseconds / 220, 0, 1);
            double eased = 1 - Math.Pow(1 - progress, 3);
            _zoom = startZoom + (targetZoom - startZoom) * eased;
            _offset = new Vector(
                startOffset.X + (targetOffset.X - startOffset.X) * eased,
                startOffset.Y + (targetOffset.Y - startOffset.Y) * eased);
            _cameraInitialized = true;
            ViewChanged?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
            if (progress < 1) return;
            timer.Stop();
        };
        timer.Start();
    }

    public void ZoomBy(double factor, Point? anchor = null)
    {
        if (ZoomLocked) return;
        _viewAnimationToken++;
        var screenAnchor = anchor ?? new Point(Bounds.Width / 2, Bounds.Height / 2);
        var worldAnchor = ToWorld(screenAnchor);
        double next = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
        _zoom = next;
        _offset = new Vector(
            screenAnchor.X - worldAnchor.X * _zoom,
            screenAnchor.Y - worldAnchor.Y * _zoom);
        ViewChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private Point ToWorld(Point screen) => new(
        (screen.X - _offset.X) / _zoom,
        (screen.Y - _offset.Y) / _zoom);

    private Point ToScreen(Point world) => new(
        world.X * _zoom + _offset.X,
        world.Y * _zoom + _offset.Y);

    private Rect VisibleWorldRect()
    {
        var topLeft = ToWorld(new Point(0, 0));
        var bottomRight = ToWorld(new Point(Bounds.Width, Bounds.Height));
        return new Rect(topLeft, bottomRight);
    }

    /// <summary>当前可见区域（世界坐标），用于把新内容放到视野中央。</summary>
    public Rect VisibleWorldBounds => VisibleWorldRect();

    /// <summary>按世界坐标从上层往下找命中的对象（用于双击编辑等场景）。</summary>
    public BoardItem? PickAt(Point world)
    {
        for (int i = _document.Items.Count - 1; i >= 0; i--)
        {
            if (_document.Items[i].HitTest(world, 8 / _zoom)) return _document.Items[i];
        }

        return null;
    }

    /// <summary>新增对象并登记到撤销栈；可选择是否立即选中它。</summary>
    public void AddItem(BoardItem item, bool select = false)
    {
        _document.Items.Add(item);
        History.Push(new ChangeCommand(Array.Empty<BoardItem>(), new[] { item }));

        if (select)
        {
            _selection.Clear();
            _selection.Add(item);
        }

        OnHistoryChanged();
    }

    public override void Render(DrawingContext context)
    {
        var viewBounds = new Rect(Bounds.Size);
        var background = Color.FromUInt32(_document.Background);
        if (background.A > 0)
        {
            _backgroundBrush.Color = background;
            context.FillRectangle(_backgroundBrush, viewBounds);
        }

        if (!_cameraInitialized && Bounds.Width > 1)
        {
            _offset = new Vector(Bounds.Width / 2, Bounds.Height / 2);
            _cameraInitialized = true;
        }

        if (_document.ShowGrid)
        {
            DrawGrid(context, viewBounds);
        }

        var visible = VisibleWorldRect();
        using (context.PushTransform(
                   Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_offset.X, _offset.Y)))
        {
            foreach (var item in _document.Items)
            {
                if (item.Bounds.Intersects(visible))
                {
                    item.Draw(context);
                }
            }

            _liveStroke?.Draw(context);
            _previewShape?.Draw(context);
        }

        DrawSelection(context);
        DrawMarquee(context);
        DrawEraserIndicator(context);
    }

    /// <summary>橡皮的擦除范围指示：与擦除半径等大的圆圈，跟随指针。</summary>
    private void DrawEraserIndicator(DrawingContext context)
    {
        if ((Tool != BoardTool.Eraser && _interaction != Interaction.Erasing)
            || _eraserScreen is not { } center) return;

        // 透明板面（桌面批注）下面是任意内容，黑白双描边保证都看得清
        var background = Color.FromUInt32(_document.Background);
        if (background.A < 0x80)
        {
            var outer = new Pen(new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)), 3).ToImmutable();
            var inner = new Pen(new SolidColorBrush(Color.FromArgb(0xE6, 0x11, 0x18, 0x20)), 1.2).ToImmutable();
            context.DrawEllipse(null, outer, center, _eraserRadiusScreen, _eraserRadiusScreen);
            context.DrawEllipse(null, inner, center, _eraserRadiusScreen, _eraserRadiusScreen);
            context.DrawEllipse(inner.Brush, null, center, 1, 1);
            return;
        }

        // 板面可能是深色也可能是浅色，圈的颜色跟着反着取，保证看得清
        bool dark = background.R * 0.299 + background.G * 0.587 + background.B * 0.114 < 128;
        byte value = dark ? (byte)0xFF : (byte)0x12;
        var fill = new SolidColorBrush(Color.FromArgb(0x1A, value, value, value)).ToImmutable();
        var stroke = new Pen(new SolidColorBrush(Color.FromArgb(0xCC, value, value, value)), 1.2).ToImmutable();

        context.DrawEllipse(fill, stroke, center, _eraserRadiusScreen, _eraserRadiusScreen);
        context.DrawEllipse(stroke.Brush, null, center, 1, 1);
    }

    /// <summary>点阵背景：深色板面上呈现低对比度网格点。</summary>
    private void DrawGrid(DrawingContext context, Rect viewBounds)
    {
        double spacing = _document.GridSize * _zoom;
        while (spacing < 16) spacing *= 2;
        if (spacing < 1) return;

        var background = Color.FromUInt32(_document.Background);
        bool dark = (background.R * 0.299 + background.G * 0.587 + background.B * 0.114) < 128;
        var color = dark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(255, 214, 218, 224);
        if (_dotBrush is null || _dotColor != color)
        {
            _dotColor = color;
            _dotBrush = new SolidColorBrush(color).ToImmutable();
        }

        const double radius = 1.15;
        double startX = _offset.X % spacing;
        if (startX > 0) startX -= spacing;
        double startY = _offset.Y % spacing;
        if (startY > 0) startY -= spacing;

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (double x = startX; x <= viewBounds.Width; x += spacing)
            {
                for (double y = startY; y <= viewBounds.Height; y += spacing)
                {
                    ctx.BeginFigure(new Point(x - radius, y - radius), true);
                    ctx.LineTo(new Point(x + radius, y - radius));
                    ctx.LineTo(new Point(x + radius, y + radius));
                    ctx.LineTo(new Point(x - radius, y + radius));
                    ctx.EndFigure(true);
                }
            }
        }

        context.DrawGeometry(_dotBrush, null, geometry);
    }

    private void DrawSelection(DrawingContext context)
    {
        if (_selection.Count == 0) return;

        var stroke = new Pen(new SolidColorBrush(Color.FromArgb(0xE6, 0x7E, 0xC4, 0xE8)), 1.5,
            new DashStyle(new double[] { 4, 3 }, 0)).ToImmutable();
        var fill = new SolidColorBrush(Color.FromArgb(0x14, 0x7E, 0xC4, 0xE8)).ToImmutable();

        _toolbarTarget = null;
        foreach (var item in _selection)
        {
            var b = item.Bounds;
            var p1 = ToScreen(new Point(b.X, b.Y));
            var p2 = ToScreen(new Point(b.Right, b.Bottom));
            var rect = new Rect(p1, p2).Inflate(4);
            context.DrawRectangle(fill, stroke, rect);

            // 单个 SolidItem 选中时显示胶囊工具栏
            if (_selection.Count == 1 && item is SolidItem solid)
            {
                solid.ShowToolbar = true;
                _toolbarTarget = solid;
                var bottomCenter = ToScreen(new Point(solid.CenterX, b.Bottom));
                solid.DrawToolbar(context, bottomCenter);
            }
            else
            {
                if (item is SolidItem st) st.ShowToolbar = false;
            }
        }

        if (_selection.Count == 1 && _selection.First() is { } selected
            && GetResizeHandle(selected) is { } handle)
        {
            var background = new SolidColorBrush(Color.FromRgb(0x7E, 0xC4, 0xE8));
            context.DrawRectangle(background, new Pen(Brushes.White, 1.5),
                new Rect(handle.X - 8, handle.Y - 8, 16, 16), 4, 4);
        }
    }

    /// <summary>判断鼠标悬停是否落在选中项的胶囊工具栏上。</summary>
    private bool TryGetToolbarButton(Point screen, out SolidItem target, out ToolbarButton btn)
    {
        target = _toolbarTarget;
        btn = ToolbarButton.None;
        if (target is null) return false;

        btn = target.HitTestToolbar(screen);
        return btn != ToolbarButton.None;
    }

    /// <summary>更新工具栏悬停状态。</summary>
    private void UpdateToolbarHover(Point screen)
    {
        if (_toolbarTarget is null) return;
        _toolbarTarget.UpdateHover(screen);
    }

    /// <summary>处理胶囊工具栏按钮点击。</summary>
    private void HandleToolbarClick(ToolbarButton btn, SolidItem solid)
    {
        switch (btn)
        {
            case ToolbarButton.Clone:
                CloneSolid(solid);
                break;
            case ToolbarButton.Delete:
                _selection.Clear();
                _document.Items.Remove(solid);
                History.Push(new ChangeCommand(new[] { solid }, Array.Empty<BoardItem>()));
                OnHistoryChanged();
                break;
            case ToolbarButton.Unfold:
                ToggleUnfoldMode(solid);
                break;
        }
    }

    /// <summary>克隆一个立体图形。</summary>
    private void CloneSolid(SolidItem solid)
    {
        var clone = new SolidItem
        {
            Kind = solid.Kind,
            CenterX = solid.CenterX + 40,
            CenterY = solid.CenterY + 40,
            Size = solid.Size,
            Height = solid.Height,
            Yaw = solid.Yaw,
            Pitch = solid.Pitch,
            Color = solid.Color,
            Width = solid.Width,
            FaceColors = new Dictionary<int, uint>(solid.FaceColors),
        };

        _document.Items.Add(clone);
        History.Push(new ChangeCommand(Array.Empty<BoardItem>(), new[] { clone }));
        _selection.Clear();
        _selection.Add(clone);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        DocumentChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>展开/切换展开图模式。</summary>
    private void ToggleUnfoldMode(SolidItem solid)
    {
        if (_unfoldModePopupOpen > 0)
        {
            // 切换到下一种展开模式
            var modes = new[] { NetMode.TShape, NetMode.LShape, NetMode.ZShape };
            int currentIdx = Array.IndexOf(modes, solid.SelectedNetMode);
            solid.SelectedNetMode = modes[(currentIdx + 1) % modes.Length];

            // 生成展开图并添加到画布
            var nets = solid.GenerateNet();
            if (nets.Count > 0)
            {
                foreach (var net in nets)
                {
                    _document.Items.Add(net);
                }
                History.Push(new ChangeCommand(Array.Empty<BoardItem>(), nets.ToArray()));
                DocumentChanged?.Invoke(this, EventArgs.Empty);
            }

            solid.ShowToolbar = true;
            _unfoldModePopupOpen = 0;
        }
        else
        {
            _unfoldModePopupOpen++;
        }

        InvalidateVisual();
    }

    private Point? GetResizeHandle(BoardItem item)
    {
        if (item is not (ImageItem or FunctionItem or SolidItem or ShapeItem)) return null;
        var rect = item switch
        {
            FunctionItem function => function.PlotArea,
            ShapeItem shape => shape.Rect,
            _ => item.Bounds,
        };
        return ToScreen(new Point(rect.Right, rect.Bottom)) + new Vector(4, 4);
    }

    private void DrawMarquee(DrawingContext context)
    {
        if (_interaction != Interaction.Marquee) return;
        var rect = new Rect(_marqueeStart, _marqueeCurrent).Normalize();
        context.DrawRectangle(
            new SolidColorBrush(Color.FromArgb(0x1A, 0x7E, 0xC4, 0xE8)),
            new Pen(new SolidColorBrush(Color.FromArgb(0xCC, 0x9F, 0xD8, 0xF2)), 1),
            rect);
    }

    private BoardItem? PickItem(Point world, double tolerance)
    {
        for (int i = _document.Items.Count - 1; i >= 0; i--)
        {
            var item = _document.Items[i];
            if (item.HitTest(world, tolerance)) return item;
        }

        return null;
    }

    private void EnsureCamera()
    {
        if (!_cameraInitialized && Bounds.Width > 1)
        {
            _offset = new Vector(Bounds.Width / 2, Bounds.Height / 2);
            _cameraInitialized = true;
        }
    }

    public void ExportPng(Stream stream)
    {
        var content = _document.ContentBounds(48);
        if (content.Width < 1 || content.Height < 1)
        {
            content = new Rect(0, 0, 960, 600);
        }

        const double scale = 2.0;
        int width = (int)Math.Clamp(Math.Ceiling(content.Width * scale), 1, 8192);
        int height = (int)Math.Clamp(Math.Ceiling(content.Height * scale), 1, 8192);

        var exportView = new ExportView(_document, content, scale)
        {
            Width = width,
            Height = height,
        };
        exportView.Measure(new Size(width, height));
        exportView.Arrange(new Rect(0, 0, width, height));

        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bitmap.Render(exportView);
        bitmap.Save(stream, (BitmapEncoderOptions?)null);
    }

    /// <summary>离屏导出视图，直接按内容范围绘制。</summary>
    private sealed class ExportView : Control
    {
        private readonly BoardDocument _document;
        private readonly Rect _content;
        private readonly double _scale;
        private readonly SolidColorBrush _background;

        public ExportView(BoardDocument document, Rect content, double scale)
        {
            _document = document;
            _content = content;
            _scale = scale;
            _background = new SolidColorBrush(Color.FromUInt32(document.Background));
        }

        public override void Render(DrawingContext context)
        {
            context.FillRectangle(_background, new Rect(Bounds.Size));
            using (context.PushTransform(
                       Matrix.CreateScale(_scale, _scale) *
                       Matrix.CreateTranslation(-_content.X * _scale, -_content.Y * _scale)))
            {
                foreach (var item in _document.Items)
                {
                    item.Draw(context);
                }
            }
        }
    }
}
