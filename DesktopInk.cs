using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Styling;
using Avalonia.Threading;
using System.Runtime.InteropServices;
using SETBoard.Board;

namespace SETBoard;

/// <summary>桌面上常驻的小浮窗：可进入桌面批注或返回白板。</summary>
internal sealed class DesktopInkBar : Window
{
    public event EventHandler? AnnotateRequested;
    public event EventHandler? RestoreRequested;
    public event EventHandler? VisualizerRequested;

    private readonly Border _shell;

    public DesktopInkBar()
    {
        Title = "SETBoard 浮窗";
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        RequestedThemeVariant = AppTheme.Variant;

        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        panel.Children.Add(InkUi.CreateIconButton("\uE70F", "桌面批注", () => AnnotateRequested?.Invoke(this, EventArgs.Empty)));
        panel.Children.Add(InkUi.CreateDivider());
        panel.Children.Add(InkUi.CreateIconButton("\uEA49", "视频展台", () => VisualizerRequested?.Invoke(this, EventArgs.Empty)));
        panel.Children.Add(InkUi.CreateIconButton("\uE7C3", "返回白板", () => RestoreRequested?.Invoke(this, EventArgs.Empty)));

        _shell = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(22),
            Padding = new Thickness(4),
            BoxShadow = BoxShadows.Parse("0 10 26 0 #66000000"),
            Child = panel,
        };
        Content = _shell;
        ApplyTheme();

        AppTheme.Changed += OnThemeChanged;
        Closed += (_, _) => AppTheme.Changed -= OnThemeChanged;

        UiaTopmost.MakeTopmost(this);
        WindowFx.FadeIn(this);
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyTheme();

    private void ApplyTheme()
    {
        RequestedThemeVariant = AppTheme.Variant;
        _shell.Background = AppTheme.GetBrush("BarBgBrush");
        _shell.BorderBrush = AppTheme.GetBrush("BarBorderBrush");
    }

    /// <summary>显示在主屏右下角（避开任务栏）。</summary>
    public void ShowAtDesktopCorner()
    {
        Show();
        Avalonia.Threading.Dispatcher.UIThread.Post(PlaceAtCorner, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void PlaceAtCorner()
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return;

        double scale = screen.Scaling;
        double width = Bounds.Width > 1 ? Bounds.Width : DesiredSize.Width;
        double height = Bounds.Height > 1 ? Bounds.Height : DesiredSize.Height;
        if (width < 1 || height < 1) return;

        var area = screen.WorkingArea;
        Position = new PixelPoint(
            area.X + area.Width - (int)(width * scale) - (int)(24 * scale),
            area.Y + area.Height - (int)(height * scale) - (int)(20 * scale));
    }
}

/// <summary>全屏透明的桌面批注层：直接在桌面与其他窗口之上书写。</summary>
internal sealed class DesktopAnnotationWindow : Window
{
    private readonly BoardCanvas _board;
    private readonly Dictionary<BoardTool, Button> _toolButtons = new();
    private readonly List<Button> _colorButtons = new();
    private readonly Button _undoButton;
    private readonly Button _redoButton;
    private readonly Border _widthPreview;
    private readonly Border _hint;
    private readonly Border _shapePanel;
    private readonly Border _inkPanel;
    private readonly Border _barShell;
    private readonly StackPanel _inkRow;
    private readonly StackPanel _eraserRow;
    private readonly Button _shapeToggle;
    private readonly Button _passThroughButton;
    private readonly Control[] _pptHiddenControls; // PPT 模式下隐藏的工具
    private RawPointerInput? _rawInput;
    private bool _passThrough;
    private BoardTool _currentTool = BoardTool.Pen;
    private Window? _barWindow; // 独立工具栏窗口：画布穿透时它仍可交互
    private bool _pptMode;
    private int _slidePage = 1; // 当前幻灯片页码，翻页按钮先按它推算目标页
    private readonly Window _prevNavWindow;
    private readonly Window _nextNavWindow;
    private readonly Window _inkPanelWindow;   // 颜色/粗细面板独立窗口
    private readonly Window _shapePanelWindow; // 图形面板独立窗口
    private readonly Dictionary<Control, Window> _panelWindows = new();
    private bool _barCollapsed;              // 工具条是否已向下收起出屏幕
    private Window? _restoreWindow;          // 收起后留在屏幕底部居中的恢复按钮
    private DispatcherTimer? _barSlideTimer; // 工具条收起/展开的位移动画

    /// <summary>点击「班级联动」：由主窗口弹出连接二维码。</summary>
    public event EventHandler? LinkRequested;

    public bool IsPptModeActive => _pptMode;

    /// <summary>当前批注页 / 总页数（PPT 模式下即幻灯片页码）。</summary>
    public (int Page, int Pages) PageState => (_board.PageNumber, _board.PageCount);

    /// <summary>手机端远程翻页（PPT 放映时同步批注页）。</summary>
    public void RemoteNavigate(int delta) => NavigateSlide(delta);

    private static readonly (BoardTool Tool, string Tip, string Data)[] ShapeItems =
    {
        (BoardTool.Line, "直线", "M5 19L19 5"),
        (BoardTool.Arrow, "箭头", "M5 19L19 5 M13.5 5H19v5.5"),
        (BoardTool.Rectangle, "矩形", "M4.5 6.5h15v11h-15z"),
        (BoardTool.Ellipse, "圆形", "M12 4.5a7.5 7.5 0 1 0 0 15a7.5 7.5 0 1 0 0-15"),
        (BoardTool.Triangle, "三角形", "M12 4.5L20 19.5H4z"),
    };

    public DesktopAnnotationWindow()
    {
        Title = "桌面批注";
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        RequestedThemeVariant = AppTheme.Variant;

        _board = new BoardCanvas();
        _board.SetDocument(new BoardDocument { Background = 0x01000000, ShowGrid = false });
        _board.SetInkColor(0xFFFF5A5F);
        _board.SetInkWidth(4);

        // 形状二级菜单：展开在主行上方
        var shapeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };
        foreach (var (tool, tip, data) in ShapeItems)
        {
            AddShape(shapeRow, tool, tip, data);
        }

        _shapePanel = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(5),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = false,
            BoxShadow = BoxShadows.Parse("0 8 22 0 #59000000"),
            Child = shapeRow,
        };

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        // 穿透工具：选中即穿透（笔迹保留、可点下层），选其他工具自动退出
        _passThroughButton = InkUi.CreateIconButton(
            "\uE962", "穿透", () => SetPassThrough(!_passThrough));
        tools.Children.Add(_passThroughButton);
        tools.Children.Add(InkUi.CreateDivider());

        AddTool(tools, "\uE70F", "画笔", BoardTool.Pen);
        AddTool(tools, "\uE7E6", "荧光笔", BoardTool.Highlighter);
        AddTool(tools, "\uE75C", "橡皮", BoardTool.Eraser);
        AddTool(tools, "\uE8B0", "选择", BoardTool.Select);
        AddTool(tools, "\uE790", "填色", BoardTool.Fill);

        // 图形工具收进二级菜单，与主窗口一致
        _shapeToggle = InkUi.CreateShapeButton(
            "M4.5 6.5h9v9h-9z M15 9.5a4.5 4.5 0 1 0 0 9a4.5 4.5 0 1 0 0-9",
            "图形", ToggleShapePanel);
        tools.Children.Add(_shapeToggle);

        // 班级联动：手机扫码翻页 / 上传照片
        var linkButton = InkUi.CreateIconButton(
            "\uE8EA", "班级联动", () => LinkRequested?.Invoke(this, EventArgs.Empty));
        tools.Children.Add(linkButton);

        var midDivider = InkUi.CreateDivider();
        tools.Children.Add(midDivider);

        _undoButton = InkUi.CreateIconButton("\uE7A7", "撤销", _board.Undo);
        _redoButton = InkUi.CreateIconButton("\uE7A6", "重做", _board.Redo);
        tools.Children.Add(_undoButton);
        tools.Children.Add(_redoButton);
        tools.Children.Add(InkUi.CreateIconButton("\uE74D", "清除", _board.ClearBoard));
        tools.Children.Add(InkUi.CreateIconButton("\uE70D", "收起", () => CollapseBar()));
        tools.Children.Add(InkUi.CreateIconButton("\uE7E8", "退出", () =>
        {
            if (_pptMode) PptInterop.ExitSlideShow(); // 退出批注时自动结束放映
            Close();
        }));

        // PPT 模式精简工具栏：保留 穿透 / 画笔 / 橡皮 / 班级联动 / 清除 / 退出，减少对幻灯片的遮挡
        _pptHiddenControls = new Control[]
        {
            _toolButtons[BoardTool.Highlighter],
            _toolButtons[BoardTool.Select],
            _toolButtons[BoardTool.Fill],
            _shapeToggle,
            midDivider,
            _undoButton,
            _redoButton,
        };

        // 颜色 / 粗细 / 预览收进二级面板，与白板一致
        _inkRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };

        AddColor(_inkRow, "白色", 0xFFFFFFFF);
        AddColor(_inkRow, "黄色", 0xFFFFD54A);
        AddColor(_inkRow, "红色", 0xFFFF5A5F);
        AddColor(_inkRow, "绿色", 0xFF51CF66);
        AddColor(_inkRow, "蓝色", 0xFF4DABF7);
        AddColor(_inkRow, "黑色", 0xFF111820);

        _inkRow.Children.Add(InkUi.CreateDivider());

        var widthSlider = new Slider
        {
            Minimum = 1,
            Maximum = 16,
            Value = _board.InkWidth,
            Width = 88,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(widthSlider, "笔迹粗细");
        widthSlider.ValueChanged += (_, e) =>
        {
            _board.SetInkWidth(e.NewValue);
            UpdateWidthPreview();
        };
        _inkRow.Children.Add(widthSlider);

        _widthPreview = new Border
        {
            Width = 28,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromUInt32(_board.InkColor)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 5, 0),
        };
        _inkRow.Children.Add(_widthPreview);

        // 橡皮大小：选中橡皮时替换颜色/粗细行
        _eraserRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, IsVisible = false };
        var eraserLabel = new TextBlock
        {
            Text = "橡皮大小",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13,
        };
        eraserLabel.Classes.Add("inktext");
        _eraserRow.Children.Add(eraserLabel);
        var eraserSlider = new Slider
        {
            Minimum = 6,
            Maximum = 48,
            Value = _board.EraserSize,
            Width = 150,
            VerticalAlignment = VerticalAlignment.Center,
        };
        eraserSlider.ValueChanged += (_, e) => _board.SetEraserSize(e.NewValue);
        _eraserRow.Children.Add(eraserSlider);

        _inkPanel = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(5),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = false,
            BoxShadow = BoxShadows.Parse("0 8 22 0 #59000000"),
            Child = new StackPanel { Children = { _inkRow, _eraserRow } },
        };

        _barShell = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(22),
            Padding = new Thickness(5),
            HorizontalAlignment = HorizontalAlignment.Center,
            BoxShadow = BoxShadows.Parse("0 8 22 0 #59000000"),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                MaxWidth = 1500,
                Content = tools,
            },
        };

        _hint = new Border
        {
            Background = Brushes.Transparent,
            Margin = new Thickness(0, 0, 0, 18),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Children = { _barShell }, // 二级面板改为独立窗口，工具条窗口只承载工具条
            },
        };

        Content = _board;

        // 工具栏独立窗口：不穿透，画布穿透时仍能选工具、翻页、退出
        _barWindow = new Window
        {
            WindowDecorations = WindowDecorations.None,
            CanResize = false,
            ShowInTaskbar = false,
            Topmost = true,
            // 只承载工具条；二级面板是独立窗口，点工具不再改变本窗口尺寸
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = Brushes.Transparent,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            Content = _hint,
        };
        UiaTopmost.MakeTopmost(_barWindow);
        _barWindow.SizeChanged += (_, _) => LayoutBarWindow();
        _barWindow.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };

        // 两角各放一组完整的翻页按钮（上一页 + 下一页），左撇子右撇子都顺手
        _prevNavWindow = CreateNavWindow(CreateNavPair());
        _nextNavWindow = CreateNavWindow(CreateNavPair());
        _prevNavWindow.SizeChanged += (_, _) => LayoutNavWindows();
        _nextNavWindow.SizeChanged += (_, _) => LayoutNavWindows();

        // 二级面板（颜色/粗细、图形）各自放在独立小窗口里，浮在工具条上方。
        // 这样点工具只切换面板窗口的显隐，承载工具条的主窗口尺寸始终不变，不会闪烁。
        _inkPanelWindow = CreatePanelWindow(_inkPanel);
        _shapePanelWindow = CreatePanelWindow(_shapePanel);
        _panelWindows[_inkPanel] = _inkPanelWindow;
        _panelWindows[_shapePanel] = _shapePanelWindow;
        // 面板窗口尺寸稳定后再校正一次位置（Show 后首次测量可能晚于 Loaded）
        _inkPanelWindow.SizeChanged += (_, _) => LayoutPanelWindow(_inkPanelWindow, _inkPanel);
        _shapePanelWindow.SizeChanged += (_, _) => LayoutPanelWindow(_shapePanelWindow, _shapePanel);

        // 收起工具条后，屏幕底部居中留一个恢复按钮（仅收起态可见）
        _restoreWindow = CreateRestoreWindow();

        // 与白板一致：点击画布任意处，自动收起颜色/粗细等二级面板
        _board.AddHandler(PointerPressedEvent, (_, _) =>
        {
            if (_inkPanel.IsVisible) SetPanelVisible(_inkPanel, false);
            if (_shapePanel.IsVisible) SetPanelVisible(_shapePanel, false);
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, true);

        // 底部工具栏区域不接收笔迹，避免笔迹从半透明面板下透出

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                return;
            }

            // PPT 模式：PageUp/PageDown / 方向键 直接翻页（即使工具栏窗口获得焦点也可用）
            if (_pptMode && (e.Key == Key.PageUp || e.Key == Key.PageDown || e.Key == Key.Left || e.Key == Key.Right))
            {
                int delta = (e.Key == Key.PageDown || e.Key == Key.Right) ? 1 : -1;
                NavigateSlide(delta);
                e.Handled = true;
                return;
            }

            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Z)
            {
                _board.Undo();
                e.Handled = true;
            }
            else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Y)
            {
                _board.Redo();
                e.Handled = true;
            }
        };

        _board.History.Changed += (_, _) => UpdateHistoryButtons();
        SetTool(BoardTool.Pen);
        // 与白板一致：二级面板默认收起，点工具按钮时展开
        _inkPanel.IsVisible = false;
        _panelsReady = true;
        UpdateColorButtons();
        UpdateWidthPreview();
        UpdateHistoryButtons();

        ApplyTheme();
        AppTheme.Changed += OnThemeChanged;

        UiaTopmost.MakeTopmost(this);
        WindowFx.FadeIn(this);
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyTheme();

    /// <summary>批注工具条的深/浅色外观；按钮与分隔线由 App.axaml 样式自动跟随。</summary>
    private void ApplyTheme()
    {
        RequestedThemeVariant = AppTheme.Variant;
        if (_barWindow is not null) _barWindow.RequestedThemeVariant = AppTheme.Variant;
        _prevNavWindow.RequestedThemeVariant = AppTheme.Variant;
        _nextNavWindow.RequestedThemeVariant = AppTheme.Variant;
        _inkPanelWindow.RequestedThemeVariant = AppTheme.Variant;
        _shapePanelWindow.RequestedThemeVariant = AppTheme.Variant;
        if (_restoreWindow is not null) _restoreWindow.RequestedThemeVariant = AppTheme.Variant;

        foreach (var panel in new[] { _shapePanel, _inkPanel, _barShell })
        {
            panel.Background = AppTheme.GetBrush("AnnotBarBgBrush");
            panel.BorderBrush = AppTheme.GetBrush("BarBorderBrush");
        }
    }

    private void AddTool(Panel panel, string glyph, string tip, BoardTool tool)
    {
        var button = InkUi.CreateIconButton(glyph, tip, () => SetTool(tool));
        _toolButtons[tool] = button;
        panel.Children.Add(button);
    }

    private void AddShape(Panel panel, BoardTool tool, string tip, string data)
    {
        var button = InkUi.CreateShapeButton(data, tip, () =>
        {
            SetTool(tool);
            SetShapePanelVisible(false);
        });
        _toolButtons[tool] = button;
        panel.Children.Add(button);
    }

    private void ToggleShapePanel() => SetShapePanelVisible(!_shapePanel.IsVisible);

    /// <summary>PPT 模式：锁定缩放和平移，显示两侧翻页按钮，工具栏精简为穿透/笔/橡皮/清除/退出。</summary>
    public void SetPptMode(bool enabled)
    {
        _pptMode = enabled;
        _board.ZoomLocked = enabled;
        if (enabled) _board.ResetView(); // 笔迹与幻灯片保持屏幕对齐

        foreach (var control in _pptHiddenControls) control.IsVisible = !enabled;

        if (enabled)
        {
            // 若当前是图形/填色等已隐藏的工具，退回画笔；并收起二级面板，避免遮挡
            if (_currentTool is not (BoardTool.Pen or BoardTool.Eraser)) SetTool(BoardTool.Pen);
            SetPanelVisible(_inkPanel, false);
            SetPanelVisible(_shapePanel, false);
        }

        LayoutBarWindow(); // 精简后工具条变窄，重新居中定位
        UpdatePageNav();
    }

    /// <summary>桌面批注模式：禁用缩放和平移，保持固定视图。</summary>
    public void SetDesktopAnnotationMode(bool enabled)
    {
        if (enabled)
        {
            _board.ZoomLocked = true;
            _board.ResetView();
        }
    }

    private void UpdatePageNav()
    {
        // 翻页浮钮在屏幕两角，仅 PPT 模式显示；穿透时同样可点（独立窗口不穿透）
        if (_pptMode)
        {
            foreach (var window in new[] { _prevNavWindow, _nextNavWindow })
            {
                if (window.IsVisible) continue;
                window.Opacity = 0; // 淡入出现
                window.Show();
                window.Opacity = 1;
            }
            // Show 后窗口尚未完成测量，须等 Loaded 再定位，否则被系统默认层叠位置覆盖
            Dispatcher.UIThread.Post(LayoutNavWindows, DispatcherPriority.Loaded);
        }
        else
        {
            _prevNavWindow.Hide();
            _nextNavWindow.Hide();
        }
    }

    /// <summary>一组翻页按钮：上一页 + 下一页，两个半透明圆形浮钮。</summary>
    private StackPanel CreateNavPair()
    {
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                CreatePageNavButton("", () => NavigateSlide(-1)),
                CreatePageNavButton("", () => NavigateSlide(1)),
            },
        };
    }

    /// <summary>翻页按钮：先按方向立即切批注页（零等待），再控制 PPT 翻页并立即核对真实页码。</summary>
    private void NavigateSlide(int delta)
    {
        _slidePage = Math.Max(1, _slidePage + delta);
        _board.GoToSlidePage(_slidePage); // 立即切换，不等每秒轮询

        if (delta > 0) PptInterop.NextSlide();
        else PptInterop.PreviousSlide();

        // COM 翻页是同步调用，立即核对；末页 / 首页等边界由这里与 watcher 共同校正
        if (PptInterop.TryGetSlideShow(out int actual)) SyncToSlide(actual);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        // PPT 模式：滚轮翻页（即使工具栏窗口获得焦点也可用）
        if (_pptMode)
        {
            int delta = e.Delta.Y > 0 ? -1 : 1; // 向上滚动=下一页，向下滚动=上一页
            NavigateSlide(delta);
            e.Handled = true;
        }
    }

    private static Window CreateNavWindow(Control content)
    {
        var window = new Window
        {
            WindowDecorations = WindowDecorations.None,
            CanResize = false,
            ShowInTaskbar = false,
            Topmost = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = Brushes.Transparent,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            Content = content,
            Transitions = new Transitions
            {
                new DoubleTransition { Property = TopLevel.OpacityProperty, Duration = TimeSpan.FromMilliseconds(160), Easing = new CubicEaseOut() },
            },
        };
        UiaTopmost.MakeTopmost(window);
        return window;
    }

    private void LayoutNavWindows()
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return;

        var area = screen.Bounds;
        double scale = screen.Scaling;
        int margin = (int)(20 * scale);
        int height = (int)(_prevNavWindow.Bounds.Height * scale);
        int nextWidth = (int)(_nextNavWindow.Bounds.Width * scale);

        _prevNavWindow.Position = new PixelPoint(area.X + margin, area.Y + area.Height - height - margin);
        _nextNavWindow.Position = new PixelPoint(area.X + area.Width - nextWidth - margin, area.Y + area.Height - height - margin);
    }

    /// <summary>二级面板独立窗口：透明、无边框、置顶，尺寸随面板内容自适应。</summary>
    private static Window CreatePanelWindow(Control content)
    {
        var window = new Window
        {
            WindowDecorations = WindowDecorations.None,
            CanResize = false,
            ShowInTaskbar = false,
            Topmost = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = Brushes.Transparent,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            Content = content,
        };
        UiaTopmost.MakeTopmost(window);
        return window;
    }

    /// <summary>把面板窗口水平居中地摆在工具条窗口正上方。</summary>
    private void LayoutPanelWindow(Window window, Control panel)
    {
        if (_barWindow is null || !window.IsVisible) return;
        double scale = window.RenderScaling;
        if (scale < 0.01) scale = 1;

        int pw = (int)Math.Ceiling(window.Bounds.Width * scale);
        int ph = (int)Math.Ceiling(window.Bounds.Height * scale);
        if (pw < 1 || ph < 1) return;

        double barScale = _barWindow.RenderScaling;
        if (barScale < 0.01) barScale = 1;
        int barW = (int)Math.Ceiling(_barWindow.ClientSize.Width * barScale);

        var barPos = _barWindow.Position;
        window.Position = new PixelPoint(
            barPos.X + (barW - pw) / 2,
            barPos.Y - ph); // 面板自身有 6px 下边距，贴在工具条上方
    }

    private static Button CreatePageNavButton(string glyph, Action action)
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
            // 显隐由所在浮钮窗口控制，按钮自身始终可见
        };
        button.Classes.Add("inknav");
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>PPT 模式 / 工具按钮：穿透选中态切换。</summary>
    public void SetPassThrough(bool enabled)
    {
        if (enabled == _passThrough) return;
        if (enabled) EnterPassThrough();
        else ExitPassThrough();
    }

    /// <summary>PPT 模式：批注页跟随幻灯片页码，原页笔迹保留，回页恢复。</summary>
    public void SyncToSlide(int slideNumber)
    {
        if (slideNumber == _slidePage) return;
        _slidePage = slideNumber;
        _board.GoToSlidePage(slideNumber);
    }

    /// <summary>穿透模式：画布不再接收鼠标/触摸，笔迹保留，可点下层内容；工具栏独立窗口不受影响。</summary>
    private void EnterPassThrough()
    {
        _passThrough = true;
        // 穿透时自动收起所有二级菜单，保持工具栏简洁
        SetPanelVisible(_inkPanel, false);
        SetPanelVisible(_shapePanel, false);
        // 与其他工具一样的选中态：穿透高亮，其余工具熄灭
        foreach (var pair in _toolButtons) InkUi.SetActive(pair.Value, false);
        InkUi.SetActive(_passThroughButton, true);
        PassThroughNative.Set(this, true);
    }

    private void ExitPassThrough()
    {
        _passThrough = false;
        InkUi.SetActive(_passThroughButton, false);
        PassThroughNative.Set(this, false);
        // 恢复当前工具的选中态
        foreach (var pair in _toolButtons) InkUi.SetActive(pair.Value, pair.Key == _currentTool);
    }

    private void SetShapePanelVisible(bool visible)
    {
        if (visible) SetPanelVisible(_inkPanel, false); // 两个面板互斥，只占一份预留高度
        SetPanelVisible(_shapePanel, visible);
    }

    private void AddColor(Panel panel, string name, uint color)
    {
        var button = InkUi.CreateColorButton(name, color, () =>
        {
            _board.SetInkColor(color);
            UpdateColorButtons();
            UpdateWidthPreview();
        });
        _colorButtons.Add(button);
        panel.Children.Add(button);
    }

    private void SetTool(BoardTool tool)
    {
        if (_passThrough) ExitPassThrough(); // 选择其他工具即退出穿透
        _currentTool = tool;
        _board.SetTool(tool);
        foreach (var pair in _toolButtons)
        {
            InkUi.SetActive(pair.Value, pair.Key == tool);
        }

        // 形状工具选中时高亮图形入口，形状行收起后也能看出当前模式
        bool isShape = false;
        foreach (var (shapeTool, _, _) in ShapeItems) isShape |= shapeTool == tool;
        InkUi.SetActive(_shapeToggle, isShape);

        // 二级面板：书写等工具显示颜色/粗细，橡皮显示大小，选择收起
        bool isEraser = tool == BoardTool.Eraser;
        bool wantsInk = !isEraser && tool != BoardTool.Select;
        _inkRow.IsVisible = wantsInk;
        _eraserRow.IsVisible = isEraser;
        bool showInk = wantsInk || isEraser;
        if (showInk) SetPanelVisible(_shapePanel, false); // 面板互斥
        SetPanelVisible(_inkPanel, showInk);
        if (!showInk) SetPanelVisible(_shapePanel, false);
    }

    private readonly Dictionary<Control, int> _panelTokens = new();
    private bool _panelsReady; // 构造期间的初始 SetTool 不应弹出面板窗口

    /// <summary>二级面板显隐：面板放在独立窗口里，显隐只切换该小窗口，工具条主窗口尺寸不变。</summary>
    private void SetPanelVisible(Control panel, bool show)
    {
        if (!_panelsReady)
        {
            panel.IsVisible = false;
            return;
        }

        int token = _panelTokens.TryGetValue(panel, out int last) ? last + 1 : 1;
        _panelTokens[panel] = token;

        var window = _panelWindows.TryGetValue(panel, out var w) ? w : null;

        panel.Transitions ??= new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(160), Easing = new CubicEaseOut() },
        };

        if (show)
        {
            panel.IsVisible = true;
            panel.Opacity = 0;
            if (window is not null && !window.IsVisible)
            {
                window.Opacity = 0;
                window.Show();
                window.Opacity = 1;
                // Show 后窗口才完成测量，须等 Loaded 再定位，否则会被系统默认位置覆盖
                Dispatcher.UIThread.Post(() =>
                {
                    if (_panelTokens[panel] == token) LayoutPanelWindow(window, panel);
                }, DispatcherPriority.Loaded);
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (_panelTokens[panel] != token) return;
                panel.Opacity = 1;
            }, DispatcherPriority.Render);
            return;
        }

        if (!panel.IsVisible) return;
        panel.Opacity = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_panelTokens[panel] != token) return;
            panel.IsVisible = false;
            window?.Hide();
        };
        timer.Start();
    }

    private void UpdateColorButtons()
    {
        foreach (var button in _colorButtons)
        {
            InkUi.SetActive(button, button.Tag is uint color && color == _board.InkColor);
        }
    }

    private void UpdateWidthPreview()
    {
        _widthPreview.Height = Math.Clamp(_board.InkWidth, 2, 16);
        _widthPreview.CornerRadius = new CornerRadius(_widthPreview.Height / 2);
        _widthPreview.Background = new SolidColorBrush(Color.FromUInt32(_board.InkColor));
    }

    private void UpdateHistoryButtons()
    {
        _undoButton.IsEnabled = _board.History.CanUndo;
        _redoButton.IsEnabled = _board.History.CanRedo;
    }

    /// <summary>把工具栏窗口的屏幕矩形登记为笔迹禁区，两侧空白仍可书写。</summary>
    private void UpdateInkExclusions()
    {
        if (_barWindow is null || !_barWindow.IsVisible || _barCollapsed || _barWindow.ClientSize.Width < 1)
        {
            _board.SetInkExclusions(null);
            return;
        }

        // 工具栏在独立窗口：屏幕像素坐标 → 本窗口 DIP → 画布坐标
        double scale = RenderScaling;
        if (scale < 0.01) scale = 1;
        var topLeft = new Point(
            (_barWindow.Position.X - Position.X) / scale,
            (_barWindow.Position.Y - Position.Y) / scale);
        var local = this.TranslatePoint(topLeft, _board);
        if (local is null) return;

        var size = _barWindow.ClientSize;
        _board.SetInkExclusions(new[] { new Rect(local.Value.X, local.Value.Y, size.Width, size.Height) });
    }

    private bool _barLayoutQueued;
    private PixelPoint _lastBarPosition = new(-1, -1);

    /// <summary>
    /// 工具条窗口固定在屏幕底部居中。窗口只装工具条本身，尺寸仅在切换 PPT 精简模式时变化，
    /// 点击工具不再改变其尺寸，因此不会再出现闪烁。收起态（_barCollapsed）由 CollapseBar /
    /// RestoreBar 控制位置，这里不再重定位，避免把已滑出屏幕的工具条拉回。
    /// </summary>
    private void LayoutBarWindow()
    {
        if (_barWindow is null || _barLayoutQueued) return;
        if (_barCollapsed) return;
        _barLayoutQueued = true;

        Dispatcher.UIThread.Post(() =>
        {
            _barLayoutQueued = false;
            if (_barWindow is null || _barCollapsed) return;

            var target = GetBarHomePosition();
            if (target is null) return;

            if (target.Value != _lastBarPosition)
            {
                _lastBarPosition = target.Value;
                _barWindow.Position = target.Value;
            }

            // 工具条位置变化后，正展开的面板跟随重定位
            if (_inkPanelWindow.IsVisible) LayoutPanelWindow(_inkPanelWindow, _inkPanel);
            if (_shapePanelWindow.IsVisible) LayoutPanelWindow(_shapePanelWindow, _shapePanel);

            UpdateInkExclusions();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>工具条展开后的目标位置：屏幕底部居中。</summary>
    private PixelPoint? GetBarHomePosition()
    {
        if (_barWindow is null) return null;
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return null;
        double scale = _barWindow.RenderScaling;
        if (scale < 0.01) scale = 1;
        var area = screen.Bounds;
        return new PixelPoint(
            area.X + (area.Width - (int)Math.Ceiling(_barWindow.ClientSize.Width * scale)) / 2,
            area.Y + area.Height - (int)Math.Ceiling(_barWindow.ClientSize.Height * scale));
    }

    /// <summary>把工具条窗口平滑滑动到目标屏幕位置（收起 / 展开共用）。</summary>
    private void SlideBarWindow(PixelPoint target, Action? onComplete = null)
    {
        if (_barWindow is null) return;
        _barSlideTimer?.Stop();

        var start = _barWindow.Position;
        if (start == target) { onComplete?.Invoke(); return; }

        const int durationMs = 180;
        const int intervalMs = 16;
        int totalSteps = Math.Max(1, durationMs / intervalMs);
        int step = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
        _barSlideTimer = timer;
        timer.Tick += (_, _) =>
        {
            step++;
            double t = Math.Min(1.0, (double)step / totalSteps);
            double ease = 1 - Math.Pow(1 - t, 3); // ease-out cubic
            int x = start.X + (int)Math.Round((target.X - start.X) * ease);
            int y = start.Y + (int)Math.Round((target.Y - start.Y) * ease);
            _barWindow.Position = new PixelPoint(x, y);

            if (step >= totalSteps)
            {
                timer.Stop();
                _barSlideTimer = null;
                _barWindow.Position = target;
                onComplete?.Invoke();
            }
        };
        timer.Start();
    }

    /// <summary>向下收起工具条到屏幕外，底部居中显示恢复按钮。</summary>
    private void CollapseBar()
    {
        if (_barWindow is null || _barCollapsed) return;

        // 收起二级面板，避免它们悬浮在屏幕外
        SetPanelVisible(_inkPanel, false);
        SetPanelVisible(_shapePanel, false);

        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return;
        var area = screen.Bounds;

        _barCollapsed = true;
        // 整体下移到屏幕底边之外，留 2px 避免与底边像素对齐时残留一条边
        var offScreen = new PixelPoint(_barWindow.Position.X, area.Y + area.Height + 2);
        SlideBarWindow(offScreen, ShowRestoreButton);
        UpdateInkExclusions();
    }

    /// <summary>从屏幕外展开工具条回到底部居中，隐藏恢复按钮。</summary>
    private void RestoreBar()
    {
        if (_barWindow is null || !_barCollapsed) return;

        HideRestoreButton();
        _barCollapsed = false;

        var home = GetBarHomePosition();
        if (home is null) { LayoutBarWindow(); return; }
        _lastBarPosition = home.Value;
        SlideBarWindow(home.Value, () =>
        {
            if (_inkPanelWindow.IsVisible) LayoutPanelWindow(_inkPanelWindow, _inkPanel);
            if (_shapePanelWindow.IsVisible) LayoutPanelWindow(_shapePanelWindow, _shapePanel);
            UpdateInkExclusions();
        });
    }

    /// <summary>收起态留在屏幕底部居中的恢复按钮：贴底的矩形按钮，底边与屏幕齐平。</summary>
    private Window CreateRestoreWindow()
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = "\uE70E", // ChevronUp：向上展开工具条
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        button.Classes.Add("inkrestore");
        button.Click += (_, _) => RestoreBar();

        var window = new Window
        {
            WindowDecorations = WindowDecorations.None,
            CanResize = false,
            ShowInTaskbar = false,
            Topmost = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = Brushes.Transparent,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            Content = button,
            Transitions = new Transitions
            {
                new DoubleTransition { Property = TopLevel.OpacityProperty, Duration = TimeSpan.FromMilliseconds(160), Easing = new CubicEaseOut() },
            },
        };
        UiaTopmost.MakeTopmost(window);
        return window;
    }

    private void ShowRestoreButton()
    {
        if (_restoreWindow is null) return;
        if (!_restoreWindow.IsVisible)
        {
            _restoreWindow.Opacity = 0;
            _restoreWindow.Show();
            _restoreWindow.Opacity = 1;
        }
        // Show 后才完成测量，等 Loaded 再定位到底部居中
        Dispatcher.UIThread.Post(LayoutRestoreWindow, DispatcherPriority.Loaded);
    }

    private void HideRestoreButton() => _restoreWindow?.Hide();

    private void LayoutRestoreWindow()
    {
        if (_restoreWindow is null) return;
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return;

        var area = screen.Bounds;
        double scale = _restoreWindow.RenderScaling;
        if (scale < 0.01) scale = 1;
        int w = (int)Math.Ceiling(_restoreWindow.Bounds.Width * scale);
        int h = (int)Math.Ceiling(_restoreWindow.Bounds.Height * scale);
        if (w < 1 || h < 1) return;

        _restoreWindow.Position = new PixelPoint(
            area.X + (area.Width - w) / 2,
            area.Y + area.Height - h); // 贴底：底边与屏幕底边齐平
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return;

        var area = screen.Bounds;
        Position = new PixelPoint(area.X, area.Y);
        Width = area.Width / screen.Scaling;
        Height = area.Height / screen.Scaling;
        _rawInput ??= RawPointerInput.Attach(this, OnRawPointerSample);
        _barWindow?.Show();
        LayoutBarWindow();
    }

    protected override void OnClosed(EventArgs e)
    {
        AppTheme.Changed -= OnThemeChanged;
        _barWindow?.Close();
        _barWindow = null;
        _prevNavWindow.Close();
        _nextNavWindow.Close();
        _inkPanelWindow.Close();
        _shapePanelWindow.Close();
        _restoreWindow?.Close();
        _rawInput?.Dispose();
        _rawInput = null;
        base.OnClosed(e);
    }

    private void OnRawPointerSample(RawPointerSample sample)
    {
        if (_passThrough) return; // 穿透时不产生笔迹

        var local = this.TranslatePoint(sample.Position, _board);
        if (local is null) return;

        switch (sample.Kind)
        {
            case RawPointerKind.Down:
                _board.RawPointerDown(sample.ContactId, local.Value, sample.Pressure, sample.IsPen);
                break;
            case RawPointerKind.Move:
                _board.RawPointerMove(sample.ContactId, local.Value, sample.Pressure);
                break;
            case RawPointerKind.Up:
                _board.RawPointerUp(sample.ContactId, sample.IsPen);
                break;
        }
    }
}

/// <summary>Win32 扩展样式：WS_EX_TRANSPARENT 让窗口跳过命中测试，实现点击穿透。</summary>
internal static class PassThroughNative
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_EX_LAYERED = 0x80000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int index, int value);

    public static void Set(Window window, bool enabled)
    {
        var handle = window.TryGetPlatformHandle();
        if (handle is null || handle.Handle == IntPtr.Zero) return;

        int style = GetWindowLong(handle.Handle, GWL_EXSTYLE);
        // LAYERED 保留（透明窗口本身需要）；仅切换 TRANSPARENT 位
        int next = enabled
            ? style | WS_EX_TRANSPARENT | WS_EX_LAYERED
            : style & ~WS_EX_TRANSPARENT;
        SetWindowLong(handle.Handle, GWL_EXSTYLE, next);
    }
}

internal static class WindowFx
{
    /// <summary>窗口显示时淡入，避免浮层生硬地“弹”出来。</summary>
    public static void FadeIn(Window window, int milliseconds = 200)
    {
        window.Opened += async (_, _) =>
        {
            var fade = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(milliseconds),
                Easing = new CubicEaseOut(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame
                    {
                        Cue = new Cue(0d),
                        Setters = { new Setter(Visual.OpacityProperty, 0d) },
                    },
                    new KeyFrame
                    {
                        Cue = new Cue(1d),
                        Setters = { new Setter(Visual.OpacityProperty, 1d) },
                    },
                },
            };
            window.Opacity = 0;
            try
            {
                await fade.RunAsync(window);
            }
            finally
            {
                window.Opacity = 1; // 兜底，避免动画被打断后停在半透明
            }
        };
    }
}

internal static class InkUi
{
    /// <summary>
    /// 统一外观的图标按钮。颜色 / 悬停 / 选中态全部交给 App.axaml 的 .inkchrome 样式，
    /// 切换深浅色主题时无需重建控件即可自动刷新。
    /// </summary>
    private static Button CreateChrome(string tip)
    {
        var button = new Button { RenderTransformOrigin = RelativePoint.Center };
        button.Classes.Add("inkchrome");

        // 不设置 ToolTip：悬停提示会干扰触屏书写
        // 按压回弹：与白板按钮一致的触控反馈
        button.PointerPressed += (_, _) => button.RenderTransform = TransformOperations.Parse("scale(0.92)");
        button.PointerReleased += (_, _) => button.RenderTransform = TransformOperations.Parse("scale(1)");
        button.PointerExited += (_, _) => button.RenderTransform = TransformOperations.Parse("scale(1)");
        return button;
    }

    /// <summary>Fluent 字形图标按钮。</summary>
    public static Button CreateIconButton(string glyph, string tip, Action action)
    {
        var button = CreateChrome(tip);
        button.Content = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>矢量图形图标按钮（形状工具）。</summary>
    public static Button CreateShapeButton(string data, string tip, Action action)
    {
        var button = CreateChrome(tip);
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.7,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        path.Classes.Add("inkshape");
        button.Content = path;
        button.Click += (_, _) => action();
        return button;
    }

    public static Button CreateColorButton(string name, uint color, Action action)
    {
        var dot = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromUInt32(color)),
        };
        dot.Classes.Add("inkswatchdot");

        var button = new Button { Tag = color, Content = dot };
        button.Classes.Add("inkswatch");
        button.Click += (_, _) => action();
        return button;
    }

    public static Border CreateDivider()
    {
        var divider = new Border();
        divider.Classes.Add("inkdivider");
        return divider;
    }

    /// <summary>选中态只切换 class，具体配色由主题样式决定。</summary>
    public static void SetActive(Button button, bool active) => button.Classes.Set("active", active);
}

