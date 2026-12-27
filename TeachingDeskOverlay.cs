using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SETBoard.Board;

namespace SETBoard;

/// <summary>讲解台页面的整体视图变换：将页面坐标映射为 位移 + 缩放，与批注画布保持同一坐标系。</summary>
internal readonly record struct TeachingPageViewport(Vector Translation, double Scale);

/// <summary>
/// 作业讲解台的全屏批注层：透明画布 + 底部白板风格批注工具栏 + 左下角返回按钮。
/// 画布独立成窗口（可穿透），工具栏/返回/颜色面板各自独立成窗口，避免透明分层窗口闪烁。
/// </summary>
internal sealed class TeachingDeskOverlay : Window
{
    private const uint DefaultInkColor = 0xFFFF6B6B;

    private readonly BoardCanvas _board;
    private readonly Dictionary<BoardTool, Button> _toolButtons = new();
    private readonly List<Button> _colorButtons = new();
    private readonly Button _passButton;
    private readonly Button _undoButton;
    private readonly Button _redoButton;
    private readonly Border _widthPreview;
    private readonly StackPanel _inkRow;
    private readonly StackPanel _eraserRow;
    private readonly Border _inkPanel;
    private readonly Border _barShell;
    private readonly Border _backShell;
    private readonly Window _barWindow;
    private readonly Window _backWindow;
    private readonly Window _inkPanelWindow;

    private bool _passThrough;
    private bool _panelsReady;
    private bool _baseReady;
    private BoardTool _currentTool = BoardTool.Pen;
    private Vector _baseOffset;

    /// <summary>画布整体视图（平移 + 缩放），页面按同一变换同步，保证笔迹与页面不偏移。</summary>
    public event EventHandler<TeachingPageViewport>? ViewportChanged;
    /// <summary>点击左下角返回按钮或按 Esc。</summary>
    public event EventHandler? BackToBoardRequested;

    private static readonly (string Name, uint Color)[] Palette =
    {
        ("白色", 0xFFFFFFFF), ("黄色", 0xFFFFD54A), ("红色", 0xFFFF6B6B), ("绿色", 0xFF51CF66),
        ("蓝色", 0xFF4DABF7), ("灰色", 0xFFADB5BD), ("橙色", 0xFFFF922B), ("紫色", 0xFFB197FC),
        ("青色", 0xFF3BC9DB), ("黑色", 0xFF20252B),
    };

    public TeachingDeskOverlay()
    {
        Title = "作业讲解台批注";
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        RequestedThemeVariant = AppTheme.Variant;

        _board = new BoardCanvas();
        _board.SetDocument(new BoardDocument { Background = 0x01000000, ShowGrid = false });
        _board.SetInkColor(DefaultInkColor);
        _board.SetInkWidth(4);
        _board.ZoomLocked = true; // 默认锁定缩放；选中「移动」工具后允许滚轮 / 双指缩放
        _board.Panned += (_, _) => RaiseViewport();
        _board.ViewChanged += (_, _) => RaiseViewport();
        _board.History.Changed += (_, _) => UpdateHistoryButtons();
        _board.AddHandler(PointerPressedEvent, (_, _) =>
        {
            if (_inkPanel is { IsVisible: true }) SetPanelVisible(false);
        }, RoutingStrategies.Bubble, true);

        // ── 底部工具栏（与主白板一致的图标 + 文字）──
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        AddTool(tools, "\uE8AB", "移动", BoardTool.Pan);
        AddTool(tools, "\uE70F", "书写", BoardTool.Pen);
        AddTool(tools, "\uE7E6", "荧光", BoardTool.Highlighter);
        AddTool(tools, "\uE75C", "擦除", BoardTool.Eraser);
        AddTool(tools, "\uE8B0", "选择", BoardTool.Select);
        tools.Children.Add(InkUi.CreateDivider());
        _undoButton = AddAction(tools, "\uE7A7", "撤销", _board.Undo);
        _redoButton = AddAction(tools, "\uE7A6", "恢复", _board.Redo);
        AddAction(tools, "\uE72C", "复位", ResetView);
        AddAction(tools, "\uE74D", "清空", _board.ClearBoard);
        tools.Children.Add(InkUi.CreateDivider());
        _passButton = AddAction(tools, "\uE962", "穿透", () => SetPassThrough(!_passThrough));

        _barShell = new Border
        {
            Background = AppTheme.GetBrush("BarBgBrush"),
            BorderBrush = AppTheme.GetBrush("PanelBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(35),
            Padding = new Thickness(6),
            Margin = new Thickness(0, 0, 0, 18),
            BoxShadow = BoxShadows.Parse("0 12 30 0 #70000000, inset 0 1 0 0 #26FFFFFF"),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxWidth = 1500,
                Content = tools,
            },
        };
        _barWindow = CreateChromeWindow(_barShell);
        _barWindow.SizeChanged += (_, _) =>
        {
            LayoutBarWindow();
            if (_inkPanel is { IsVisible: true }) LayoutPanelWindow();
        };
        _barWindow.KeyDown += (_, e) => HandleKey(e);

        // ── 左下角返回按钮 ──
        var backContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        var backIcon = new TextBlock
        {
            Text = "\uE72B",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var backLabel = new TextBlock { Text = "返回", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        backContent.Children.Add(backIcon);
        backContent.Children.Add(backLabel);
        var backButton = new Button { Content = backContent };
        backButton.Classes.Add("deskBack");
        backButton.Click += (_, _) => BackToBoardRequested?.Invoke(this, EventArgs.Empty);
        _backShell = new Border
        {
            Background = AppTheme.GetBrush("BarBgBrush"),
            BorderBrush = AppTheme.GetBrush("BarBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(23),
            BoxShadow = BoxShadows.Parse("0 10 26 0 #66000000"),
            Margin = new Thickness(18, 0, 0, 18),
            Child = backButton,
        };
        _backWindow = CreateChromeWindow(_backShell);
        _backWindow.SizeChanged += (_, _) => LayoutBackWindow();
        _backWindow.KeyDown += (_, e) => HandleKey(e);

        // ── 颜色 / 粗细 / 橡皮大小二级面板（独立小窗口）──
        _inkRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var (name, color) in Palette)
        {
            var swatch = InkUi.CreateColorButton(name, color, () =>
            {
                _board.SetInkColor(color);
                UpdateColorButtons();
                UpdateWidthPreview();
            });
            _colorButtons.Add(swatch);
            _inkRow.Children.Add(swatch);
        }
        _inkRow.Children.Add(InkUi.CreateDivider());

        var widthSlider = new Slider
        {
            Minimum = 1,
            Maximum = 16,
            Value = _board.InkWidth,
            Width = 120,
            VerticalAlignment = VerticalAlignment.Center,
        };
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
            Background = AppTheme.GetBrush("BarBgBrush"),
            BorderBrush = AppTheme.GetBrush("BarBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(5),
            Margin = new Thickness(0, 0, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = false,
            BoxShadow = BoxShadows.Parse("0 8 22 0 #59000000"),
            Child = new StackPanel { Children = { _inkRow, _eraserRow } },
        };
        _inkPanelWindow = CreateChromeWindow(_inkPanel);

        Content = _board;

        KeyDown += (_, e) => HandleKey(e);
        AppTheme.Changed += OnThemeChanged;

        _currentTool = BoardTool.Pen;
        _board.SetTool(BoardTool.Pen);
        UpdateToolStates();
        UpdateColorButtons();
        UpdateWidthPreview();
        UpdateHistoryButtons();
    }

    private static Window CreateChromeWindow(Control content) => new()
    {
        WindowDecorations = WindowDecorations.None,
        CanResize = false,
        ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.Manual,
        SizeToContent = SizeToContent.WidthAndHeight,
        Background = Brushes.Transparent,
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
        Content = content,
    };

    private static Button CreateToolButton(string glyph, string label, Action action)
    {
        var icon = new TextBlock { Text = glyph };
        icon.Classes.Add("deskIcon");
        var text = new TextBlock { Text = label };
        text.Classes.Add("deskLabel");

        var button = new Button
        {
            Content = new StackPanel { Children = { icon, text } },
        };
        button.Classes.Add("deskTool");
        button.Click += (_, _) => action();
        return button;
    }

    private void AddTool(Panel panel, string glyph, string label, BoardTool tool)
    {
        var button = CreateToolButton(glyph, label, () => SetTool(tool));
        _toolButtons[tool] = button;
        panel.Children.Add(button);
    }

    private Button AddAction(Panel panel, string glyph, string label, Action action)
    {
        var button = CreateToolButton(glyph, label, action);
        panel.Children.Add(button);
        return button;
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

        _barWindow.Show(this);
        _backWindow.Show(this);
        // 面板窗口先以透明方式 Show 一次挂上 Owner，之后只切换显隐
        _inkPanelWindow.Opacity = 0;
        _inkPanelWindow.Show(this);
        _inkPanelWindow.Hide();
        _inkPanelWindow.Opacity = 1;
        _panelsReady = true;

        SetPassThrough(true); // 默认穿透，进入后可直接操作讲解台页面；选画笔/移动等工具即退出穿透

        Dispatcher.UIThread.Post(() =>
        {
            if (_board.Bounds.Width < 1) return;
            _baseOffset = new Vector(_board.Bounds.Width / 2, _board.Bounds.Height / 2);
            _baseReady = true;
            _board.SetViewInstant(1.0, _baseOffset);
            RaiseViewport();
            LayoutBarWindow();
            LayoutBackWindow();
        }, DispatcherPriority.Loaded);
    }

    protected override void OnClosed(EventArgs e)
    {
        AppTheme.Changed -= OnThemeChanged;
        _barWindow.Close();
        _backWindow.Close();
        _inkPanelWindow.Close();
        base.OnClosed(e);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        RequestedThemeVariant = AppTheme.Variant;
        _barWindow.RequestedThemeVariant = AppTheme.Variant;
        _backWindow.RequestedThemeVariant = AppTheme.Variant;
        _inkPanelWindow.RequestedThemeVariant = AppTheme.Variant;
        _barShell.Background = AppTheme.GetBrush("BarBgBrush");
        _barShell.BorderBrush = AppTheme.GetBrush("PanelBorderBrush");
        _backShell.Background = AppTheme.GetBrush("BarBgBrush");
        _backShell.BorderBrush = AppTheme.GetBrush("BarBorderBrush");
        _inkPanel.Background = AppTheme.GetBrush("BarBgBrush");
        _inkPanel.BorderBrush = AppTheme.GetBrush("BarBorderBrush");
    }

    private void HandleKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            BackToBoardRequested?.Invoke(this, EventArgs.Empty);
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
    }

    /// <summary>把画布的缩放 / 平移换算成页面变换：页面初始屏幕坐标 S0 经画布后为 S0*zoom + offset，
    /// 即 translate(offset - base*zoom) scale(zoom)，与笔迹使用同一变换来源。</summary>
    private void RaiseViewport()
    {
        if (!_baseReady) return;
        double zoom = _board.Zoom;
        var offset = _board.ViewOffset;
        var translation = new Vector(offset.X - _baseOffset.X * zoom, offset.Y - _baseOffset.Y * zoom);
        ViewportChanged?.Invoke(this, new TeachingPageViewport(translation, zoom));
    }

    /// <summary>复位：笔迹视图与页面同时回到初始位置与初始缩放。</summary>
    private void ResetView()
    {
        if (!_baseReady) return;
        _board.SetViewInstant(1.0, _baseOffset);
    }

    /// <summary>穿透：批注层不接收输入，笔迹保留，可直接点击 / 滚动讲解台页面。</summary>
    private void SetPassThrough(bool enabled)
    {
        if (enabled == _passThrough)
        {
            UpdateToolStates();
            return;
        }

        _passThrough = enabled;
        if (enabled)
        {
            SetPanelVisible(false);
        }
        PassThroughNative.Set(this, enabled);
        UpdateToolStates();
    }

    private void UpdateToolStates()
    {
        foreach (var pair in _toolButtons)
            InkUi.SetActive(pair.Value, !_passThrough && pair.Key == _currentTool);
        InkUi.SetActive(_passButton, _passThrough);
    }

    private void SetTool(BoardTool tool)
    {
        if (_passThrough)
        {
            _passThrough = false;
            PassThroughNative.Set(this, false);
        }

        _currentTool = tool;
        _board.SetTool(tool);
        _board.ZoomLocked = tool != BoardTool.Pan; // 「移动」工具支持滚轮 / 双指放大缩小
        UpdateToolStates();

        bool isEraser = tool == BoardTool.Eraser;
        bool wantsInk = tool is BoardTool.Pen or BoardTool.Highlighter;
        _inkRow.IsVisible = wantsInk;
        _eraserRow.IsVisible = isEraser;
        SetPanelVisible(wantsInk || isEraser);
    }

    private void SetPanelVisible(bool show)
    {
        if (!_panelsReady)
        {
            _inkPanel.IsVisible = false;
            return;
        }

        if (show)
        {
            _inkPanel.IsVisible = true;
            if (!_inkPanelWindow.IsVisible)
            {
                LayoutPanelWindow();
                _inkPanelWindow.Show();
                Dispatcher.UIThread.Post(() =>
                {
                    if (_inkPanel.IsVisible) LayoutPanelWindow();
                }, DispatcherPriority.Loaded);
            }
            else
            {
                LayoutPanelWindow();
            }
        }
        else
        {
            _inkPanel.IsVisible = false;
            _inkPanelWindow.Hide();
        }
    }

    private void UpdateColorButtons()
    {
        foreach (var button in _colorButtons)
            InkUi.SetActive(button, button.Tag is uint color && color == _board.InkColor);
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

    private void LayoutBarWindow()
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null || _barWindow.ClientSize.Width < 1) return;
        double scale = _barWindow.RenderScaling;
        if (scale < 0.01) scale = 1;
        var area = screen.Bounds;
        int w = (int)Math.Ceiling(_barWindow.ClientSize.Width * scale);
        int h = (int)Math.Ceiling(_barWindow.ClientSize.Height * scale);
        _barWindow.Position = new PixelPoint(
            area.X + (area.Width - w) / 2,
            area.Y + area.Height - h);
    }

    private void LayoutBackWindow()
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null || _backWindow.ClientSize.Width < 1) return;
        double scale = _backWindow.RenderScaling;
        if (scale < 0.01) scale = 1;
        var area = screen.Bounds;
        int h = (int)Math.Ceiling(_backWindow.ClientSize.Height * scale);
        _backWindow.Position = new PixelPoint(area.X, area.Y + area.Height - h);
    }

    private void LayoutPanelWindow()
    {
        if (!_inkPanelWindow.IsVisible && _inkPanelWindow.ClientSize.Width < 1) return;
        double scale = _inkPanelWindow.RenderScaling;
        if (scale < 0.01) scale = 1;
        int pw = (int)Math.Ceiling(_inkPanelWindow.ClientSize.Width * scale);
        int ph = (int)Math.Ceiling(_inkPanelWindow.ClientSize.Height * scale);
        if (pw < 1 || ph < 1) return;

        double barScale = _barWindow.RenderScaling;
        if (barScale < 0.01) barScale = 1;
        int barW = (int)Math.Ceiling(_barWindow.ClientSize.Width * barScale);
        var barPos = _barWindow.Position;
        _inkPanelWindow.Position = new PixelPoint(
            barPos.X + (barW - pw) / 2,
            barPos.Y - ph);
    }
}